"""The ingestion worker (`ai-worker` container): consumes `document.uploaded` / `document.deleted`.

This is the composition root: the only place that names concrete adapters. One message at a time
(prefetch 1): ingestion is CPU heavy, and a message that is being retried holds the consumer back,
which doubles as the backoff. A stopping worker cancels the consumer and gives the message it is
working on `shutdown_grace_seconds` to finish; anything unfinished goes back to the broker.
"""

import asyncio
import contextlib
import logging
import signal
from collections.abc import Awaitable, Callable
from typing import Any

import aio_pika
from aio_pika.abc import AbstractIncomingMessage, AbstractRobustConnection
from qdrant_client import AsyncQdrantClient

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.embeddings.local_e5 import LocalE5Embedder
from app.adapters.extraction.sandboxed import SandboxedExtractor
from app.adapters.messaging.base import EventPublisher
from app.adapters.messaging.consumer import settle
from app.adapters.messaging.publisher import AioPikaPublisher
from app.adapters.messaging.topology import declare_topology
from app.adapters.vectorstore.qdrant_store import QdrantVectorStore, create_qdrant_client
from app.config import WorkerSettings
from app.core.topology import INGESTION_QUEUE, MAX_DELIVERY_ATTEMPTS
from app.logging_config import configure_logging
from app.services.ingestion_handler import IngestionMessageHandler
from app.services.ingestion_service import IngestionService

logger = logging.getLogger(__name__)

FAKE_EMBEDDING_DIMENSION = (
    384  # the size of multilingual-e5-small, so a collection works with either backend
)

Connect = Callable[..., Awaitable[AbstractRobustConnection]]


class WorkerConfigurationError(RuntimeError):
    """The worker cannot start with the settings it was given (the text never contains a secret)."""


def build_embedder(settings: WorkerSettings) -> EmbeddingModel:
    if settings.embedding_backend == "fake":
        return FakeEmbedder(dimension=FAKE_EMBEDDING_DIMENSION)
    return LocalE5Embedder(settings.embedding_model, batch_size=settings.embedding_batch_size)


def build_service(
    settings: WorkerSettings,
    *,
    embedder: EmbeddingModel,
    qdrant: AsyncQdrantClient,
    publisher: EventPublisher,
) -> IngestionService:
    return IngestionService(
        extractor=SandboxedExtractor(
            max_pages=settings.max_pdf_pages,
            max_chars=settings.max_pdf_chars,
            timeout_seconds=settings.pdf_timeout_seconds,
            memory_limit_mb=settings.pdf_memory_limit_mb,
        ),
        embedder=embedder,
        store=QdrantVectorStore(
            qdrant,
            collection=settings.qdrant_collection,
            batch_size=settings.embedding_batch_size * 2,
        ),
        publisher=publisher,
        files_root=settings.files_root,
        chunk_target_tokens=settings.chunk_target_tokens,
        chunk_overlap_ratio=settings.chunk_overlap_ratio,
        max_file_bytes=settings.max_file_bytes,
        embed_batch_size=settings.embedding_batch_size,
    )


def _broker_login(settings: WorkerSettings) -> tuple[str, str]:
    user = settings.rabbitmq_user
    password = settings.rabbitmq_password.get_secret_value() if settings.rabbitmq_password else None
    if not user or not password:
        raise WorkerConfigurationError("RABBITMQ_USER and RABBITMQ_PASSWORD must be set.")
    return user, password


async def run(
    stop: asyncio.Event,
    settings: WorkerSettings | None = None,
    *,
    connect: Connect = aio_pika.connect_robust,
) -> None:
    settings = settings or WorkerSettings()
    user, password = _broker_login(settings)

    embedder = build_embedder(settings)
    # Loads the model now: a missing library or model fails start-up, not the first message.
    await asyncio.to_thread(lambda: embedder.dimension)

    qdrant = create_qdrant_client(
        settings.qdrant_url,
        settings.qdrant_api_key.get_secret_value() if settings.qdrant_api_key else None,
    )
    connection = await connect(
        host=settings.rabbitmq_host,
        port=settings.rabbitmq_port,
        login=user,
        password=password,
        virtualhost=settings.rabbitmq_vhost,
    )
    try:
        # on_return_raises: with aio-pika's default a returned (unroutable) message is silently
        # dropped, and the failure report or the retry that nobody can receive would vanish instead
        # of failing.
        channel = await connection.channel(on_return_raises=True)
        await channel.set_qos(prefetch_count=1)
        exchange = await declare_topology(channel)
        publisher = AioPikaPublisher(exchange)
        handler = IngestionMessageHandler(
            build_service(settings, embedder=embedder, qdrant=qdrant, publisher=publisher),
            max_attempts=MAX_DELIVERY_ATTEMPTS,
            retry_base_seconds=settings.retry_base_seconds,
            retry_cap_seconds=settings.retry_cap_seconds,
        )

        queue = await channel.get_queue(INGESTION_QUEUE, ensure=True)
        in_flight: set[asyncio.Task[Any]] = set()

        async def on_message(message: AbstractIncomingMessage) -> None:
            task = asyncio.current_task()
            if task is not None:
                in_flight.add(task)
            try:
                await settle(message, handler, publisher.republish)
            finally:
                if task is not None:
                    in_flight.discard(task)

        consumer_tag = await queue.consume(on_message)
        logger.info("ingestion worker started")
        await stop.wait()

        await queue.cancel(consumer_tag)
        if in_flight:
            logger.info("waiting for %d message(s) in progress", len(in_flight))
            await asyncio.wait(in_flight, timeout=settings.shutdown_grace_seconds)
        logger.info("ingestion worker stopped")
    finally:
        await connection.close()
        await qdrant.close()


async def _serve() -> None:
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        with contextlib.suppress(NotImplementedError):  # Windows has no loop signal handlers
            loop.add_signal_handler(sig, stop.set)
    await run(stop)


def main() -> None:
    configure_logging(WorkerSettings().log_level)
    asyncio.run(_serve())


if __name__ == "__main__":
    main()
