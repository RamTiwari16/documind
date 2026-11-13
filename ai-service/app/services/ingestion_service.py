"""Ingestion: stored PDF -> pages -> chunks -> injection scan -> embeddings -> Qdrant -> event.

Safe to run twice for the same document: the point ids are derived from the document id and
the chunk number, a shorter re-run removes the chunks above the new count, and the "ingested"
event is simply sent again. That is what lets the broker redeliver a message after a crash.

Failures are raised as `IngestionError` with a stable code, classified as permanent (retrying
cannot help) or transient. Nothing here puts extracted text, file names or exception text into
a log line, an error code or a message: documents may contain personal data.
"""

import asyncio
import hashlib
import logging
from collections.abc import Sequence
from dataclasses import replace
from pathlib import Path
from typing import Any
from uuid import UUID

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.extraction.base import TextExtractor
from app.adapters.messaging.base import EventPublisher
from app.adapters.vectorstore.base import ChunkPoint, VectorStore
from app.core.chunking import Chunk, chunk_pages
from app.core.errors import (
    IngestionError,
    PermanentIngestionError,
    TransientIngestionError,
    message_for,
)
from app.core.ids import point_id
from app.core.injection import scan, strip_tag_characters
from app.core.messages import (
    DocumentDeleted,
    DocumentFailed,
    DocumentIngested,
    DocumentUploaded,
)
from app.core.paths import UnsafeStoragePathError, resolve_storage_path

logger = logging.getLogger(__name__)


class IngestionService:
    def __init__(
        self,
        *,
        extractor: TextExtractor,
        embedder: EmbeddingModel,
        store: VectorStore,
        publisher: EventPublisher,
        files_root: Path,
        chunk_target_tokens: int,
        chunk_overlap_ratio: float,
        max_file_bytes: int,
        embed_batch_size: int,
    ) -> None:
        self._extractor = extractor
        self._embedder = embedder
        self._store = store
        self._publisher = publisher
        self._files_root = files_root
        self._chunk_target_tokens = chunk_target_tokens
        self._chunk_overlap_ratio = chunk_overlap_ratio
        self._max_file_bytes = max_file_bytes
        self._embed_batch_size = max(1, embed_batch_size)

    async def handle_uploaded(self, message: DocumentUploaded) -> None:
        data = await self._read_verified(message)
        pages = await asyncio.to_thread(self._extractor.extract, data)
        chunks = chunk_pages(
            pages,
            target_tokens=self._chunk_target_tokens,
            overlap_ratio=self._chunk_overlap_ratio,
        )
        if not chunks:
            raise PermanentIngestionError("Pdf.NoText")

        # Scan what the file really contains; store and embed only the visible text.
        flags = [scan(chunk.text) for chunk in chunks]
        chunks = [replace(chunk, text=strip_tag_characters(chunk.text)) for chunk in chunks]
        vectors = await self._embed([chunk.text for chunk in chunks])
        points = [
            ChunkPoint(
                id=point_id(message.document_id, chunk.chunk_no),
                vector=vector,
                payload=self._payload(message, chunk, chunk_flags),
            )
            for chunk, vector, chunk_flags in zip(chunks, vectors, flags, strict=True)
        ]
        await self._write(message.document_id, points)

        document_flags = sorted({flag for chunk_flags in flags for flag in chunk_flags})
        event = DocumentIngested(
            document_id=message.document_id,
            chunk_count=len(chunks),
            injection_flags=document_flags,
        )
        try:
            await self._publisher.publish_ingested(event, message.correlation_id)
        except Exception as exc:
            raise TransientIngestionError("Messaging.PublishFailed") from exc

        logger.info(
            "document %s ingested: %d chunks, %d injection flags",
            message.document_id,
            len(chunks),
            len(document_flags),
        )

    async def remove(self, message: DocumentDeleted) -> None:
        try:
            await self._store.delete_document(message.document_id)
        except IngestionError:
            raise
        except Exception as exc:
            raise TransientIngestionError("VectorStore.Unavailable") from exc
        logger.info("document %s removed from the search index", message.document_id)

    async def report_failure(
        self, document_id: UUID, error_code: str, correlation_id: str | None
    ) -> None:
        event = DocumentFailed(
            document_id=document_id, error_code=error_code, message=message_for(error_code)
        )
        await self._publisher.publish_failed(event, correlation_id)
        logger.warning("document %s failed: %s", document_id, error_code)

    async def _read_verified(self, message: DocumentUploaded) -> bytes:
        try:
            path = resolve_storage_path(self._files_root, message.storage_path)
        except UnsafeStoragePathError as exc:
            raise PermanentIngestionError("File.PathRejected") from exc

        data = await asyncio.to_thread(self._read_limited, path)
        if hashlib.sha256(data).hexdigest() != message.content_hash:
            raise PermanentIngestionError("File.HashMismatch")
        return data

    def _read_limited(self, path: Path) -> bytes:
        try:
            if path.stat().st_size > self._max_file_bytes:
                raise PermanentIngestionError("File.TooLarge")
            with path.open("rb") as handle:
                data = handle.read(self._max_file_bytes + 1)  # the file may have grown since stat
        except OSError as exc:
            raise TransientIngestionError("File.NotFound") from exc
        if len(data) > self._max_file_bytes:
            raise PermanentIngestionError("File.TooLarge")
        return data

    async def _embed(self, texts: Sequence[str]) -> list[list[float]]:
        vectors: list[list[float]] = []
        for start in range(0, len(texts), self._embed_batch_size):
            batch = texts[start : start + self._embed_batch_size]
            try:
                embedded = await self._embedder.embed_passages(batch)
            except Exception as exc:
                logger.warning("embedding failed: %s", type(exc).__name__)
                raise TransientIngestionError("Embedding.Failed") from exc
            if len(embedded) != len(batch):
                raise TransientIngestionError("Embedding.Failed")
            vectors.extend(embedded)
        return vectors

    async def _write(self, document_id: UUID, points: list[ChunkPoint]) -> None:
        try:
            await self._store.ensure_collection(self._embedder.dimension)
            await self._store.upsert(points)
            await self._store.delete_chunks_from(document_id, len(points))
        except IngestionError:
            raise
        except Exception as exc:
            logger.warning("vector store failed: %s", type(exc).__name__)
            raise TransientIngestionError("VectorStore.Unavailable") from exc

    def _payload(
        self, message: DocumentUploaded, chunk: Chunk, flags: Sequence[str]
    ) -> dict[str, Any]:
        return {
            "documentId": str(message.document_id),
            "folderId": str(message.folder_id),
            "fileName": strip_tag_characters(message.file_name),
            "page": chunk.page,
            "chunkNo": chunk.chunk_no,
            "text": chunk.text,
            "embeddingModel": self._embedder.model_name,
            "injectionSuspected": bool(flags),
        }
