"""Wires the chat turn for the HTTP container (the only place besides `worker.py` that names
concrete adapters).

The ingestion worker never imports this module: it must not receive the Gemini key or the internal
API key, and this is where the Gemini client is built.
"""

import asyncio
import logging
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field

from qdrant_client import AsyncQdrantClient

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.embeddings.local_e5 import LocalE5Embedder
from app.adapters.llm.base import LlmClient
from app.adapters.llm.gemini import GeminiClient
from app.adapters.llm.ollama import OllamaClient
from app.adapters.llm.resilient import ResilientLlmClient
from app.adapters.pii.presidio_detector import PresidioDetector
from app.adapters.tools.base import ToolExecutor
from app.adapters.tools.http_executor import HttpToolExecutor
from app.adapters.vectorstore.qdrant_store import QdrantVectorStore
from app.config import STREAM_IDLE_LIMIT_SECONDS, Settings
from app.core.context_budget import BudgetLimits
from app.logging_config import configure_logging
from app.services.chat_orchestrator import ChatConfig, ChatOrchestrator

logger = logging.getLogger(__name__)

FAKE_EMBEDDING_DIMENSION = 384  # the size of multilingual-e5-small, as in the worker


def build_embedder(settings: Settings) -> EmbeddingModel:
    if settings.embedding_backend == "fake":
        return FakeEmbedder(dimension=FAKE_EMBEDDING_DIMENSION)
    return LocalE5Embedder(settings.embedding_model)


def build_chat_config(settings: Settings) -> ChatConfig:
    return ChatConfig(
        top_k=settings.retrieval_top_k,
        score_threshold=settings.retrieval_score_threshold,
        limits=BudgetLimits(
            system=settings.budget_system_tokens,
            user_context=settings.budget_user_context_tokens,
            memories=settings.budget_memories_tokens,
            history=settings.budget_history_tokens,
            documents=settings.budget_documents_tokens,
            answer=settings.budget_answer_tokens,
        ),
        temperature=settings.llm_temperature,
        summary_top_k=settings.summary_top_k,
        summary_trigger_messages=settings.summary_trigger_messages,
        intent_min_confidence=settings.intent_min_confidence,
        mask_answers=settings.pii_mask_answers,
        small_model_seconds=settings.rewrite_timeout_seconds,
        tool_timeout_seconds=settings.tool_timeout_seconds,
        tool_max_iterations=settings.tool_max_iterations,
    )


@dataclass
class ChatRuntime:
    orchestrator: ChatOrchestrator
    closers: list[Callable[[], Awaitable[None]]] = field(default_factory=list)
    warm_up: asyncio.Task[None] | None = None

    async def aclose(self) -> None:
        if self.warm_up is not None and not self.warm_up.done():
            self.warm_up.cancel()
        for close in self.closers:
            await close()


async def warm_up_embedder(embedder: EmbeddingModel) -> None:
    """Loads the embedding model in the background, best effort.

    The model is downloaded by the ingestion worker into a volume this service reads (offline), so
    on a fresh `docker compose up` it may not be there yet. Failing to start for that would restart
    the container in a loop; instead the service is up at once (`/health` answers), the first
    question that needs the model fails as `internal_error`, and the next one finds it. Nothing
    caches a failure: every question retries the load."""
    try:
        await asyncio.to_thread(lambda: embedder.dimension)
    except Exception as exc:
        logger.warning(
            "the embedding model is not available yet (%s): questions fail until it is",
            type(exc).__name__,
        )


def build_llm(settings: Settings, closers: list[Callable[[], Awaitable[None]]]) -> LlmClient:
    """Gemini first (retried with backoff), Ollama as the fallback. Without a Gemini key Ollama is
    the only model and is treated as the primary one (`fallbackUsed` stays false)."""
    gemini: GeminiClient | None = None
    key = settings.gemini_api_key.get_secret_value() if settings.gemini_api_key else ""
    if key and settings.llm_model_main and settings.llm_model_small:
        gemini = GeminiClient(
            api_key=key,
            model_main=settings.llm_model_main,
            model_small=settings.llm_model_small,
            timeout_seconds=settings.llm_timeout_seconds,
            thinking_budget=settings.llm_thinking_budget,
            routes=settings.routing,
        )
        closers.append(gemini.aclose)
    ollama: OllamaClient | None = None
    if settings.ollama_model:
        ollama = OllamaClient(
            base_url=settings.ollama_url,
            model=settings.ollama_model,
            timeout_seconds=settings.ollama_timeout_seconds,
            num_ctx=settings.ollama_num_ctx,
        )
        closers.append(ollama.aclose)
    if gemini is None and ollama is None:
        logger.warning("no LLM is configured (no GEMINI_API_KEY, no OLLAMA_MODEL): chats will fail")

    primary, fallback = (gemini, ollama) if gemini else (ollama, None)
    return ResilientLlmClient(
        primary,
        fallback,
        max_retries=settings.llm_max_retries,
        backoff_base_seconds=settings.llm_backoff_base_seconds,
        backoff_cap_seconds=settings.llm_backoff_cap_seconds,
        primary_timeout_seconds=(
            settings.llm_timeout_seconds if gemini else settings.ollama_timeout_seconds
        ),
        fallback_timeout_seconds=settings.ollama_timeout_seconds,
        rewrite_timeout_seconds=settings.rewrite_timeout_seconds,
        breaker_failures=settings.llm_breaker_failures,
        breaker_cooldown_seconds=settings.llm_breaker_cooldown_seconds,
    )


def build_tool_executor(
    settings: Settings, closers: list[Callable[[], Awaitable[None]]]
) -> ToolExecutor | None:
    """The HTTP executor for the .NET tool endpoint, or None (no tools) without `TOOLS_BASE_URL`.
    The internal API key is the same shared secret the API uses towards this service."""
    if not settings.tools_base_url:
        logger.info("no TOOLS_BASE_URL: the assistant answers without tools")
        return None
    executor = HttpToolExecutor(
        base_url=settings.tools_base_url,
        internal_api_key=settings.internal_api_key.get_secret_value(),
        timeout_seconds=settings.tool_timeout_seconds,
    )
    closers.append(executor.aclose)
    return executor


def warn_if_silence_can_exceed_the_relay_limit(settings: Settings) -> None:
    """The .NET relay cuts a silent AI service off after `STREAM_IDLE_LIMIT_SECONDS` (its default).
    Settings whose worst case is longer (Ollama alone, or a long Gemini timeout plus Ollama) can be
    cut off while still working: say so at start-up."""
    worst = settings.worst_case_first_token_seconds
    if worst > STREAM_IDLE_LIMIT_SECONDS:
        logger.warning(
            "the longest silence before the first answer event is %.0f s with these settings, "
            "above the %.0f s the API waits (AiService__StreamIdleTimeout): lower the LLM "
            "timeouts or retries, or raise that setting",
            worst,
            STREAM_IDLE_LIMIT_SECONDS,
        )


async def build_chat_runtime(settings: Settings) -> ChatRuntime:
    warn_if_silence_can_exceed_the_relay_limit(settings)
    # The PII detector comes first and is built eagerly (it is offline, so nothing here waits for a
    # network). If it cannot be built this raises before anything is opened and the service does
    # not start: there is no silent mode in which answers and logs go out unmasked (ADR-018, fail
    # closed).
    detector = PresidioDetector()
    # The log filter needs the detector, which only exists now (`create_app_from_env` configured
    # logging before). Configuring again is safe: it replaces the handler, so there is one filter.
    configure_logging(settings.log_level, detector)
    closers: list[Callable[[], Awaitable[None]]] = []
    embedder = build_embedder(settings)

    qdrant = AsyncQdrantClient(
        url=settings.qdrant_url,
        api_key=settings.qdrant_api_key.get_secret_value() if settings.qdrant_api_key else None,
    )
    closers.append(qdrant.close)
    orchestrator = ChatOrchestrator(
        embedder=embedder,
        store=QdrantVectorStore(qdrant, collection=settings.qdrant_collection),
        llm=build_llm(settings, closers),
        config=build_chat_config(settings),
        pii=detector,
        tools=build_tool_executor(settings, closers),
    )
    return ChatRuntime(
        orchestrator, closers, warm_up=asyncio.create_task(warm_up_embedder(embedder))
    )
