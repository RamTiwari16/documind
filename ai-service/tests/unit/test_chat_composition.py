"""Wiring of the chat turn for the HTTP container (no network: nothing is called)."""

import asyncio
from collections.abc import Awaitable, Callable
from typing import ClassVar

import pytest
from fastapi.testclient import TestClient

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.embeddings.local_e5 import LocalE5Embedder
from app.adapters.llm.base import LlmMessage, LlmRequest, LlmUnavailableError
from app.chat_composition import (
    FAKE_EMBEDDING_DIMENSION,
    ChatRuntime,
    build_chat_config,
    build_chat_runtime,
    build_embedder,
    build_llm,
    warm_up_embedder,
)
from app.config import Settings
from app.main import create_app
from tests.conftest import TEST_API_KEY

REQUEST = LlmRequest(task="answer", messages=(LlmMessage("user", "hi"),), max_output_tokens=10)
Closer = Callable[[], Awaitable[None]]


def make_settings(**changes: object) -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def test_the_fake_embedding_backend_has_the_size_of_the_real_model() -> None:
    embedder = build_embedder(make_settings(embedding_backend="fake"))

    assert isinstance(embedder, FakeEmbedder)
    assert embedder.dimension == FAKE_EMBEDDING_DIMENSION == 384


def test_the_e5_backend_uses_the_configured_model_without_loading_it() -> None:
    embedder = build_embedder(make_settings(embedding_model="some/e5-model"))

    assert isinstance(embedder, LocalE5Embedder)
    assert embedder.model_name == "some/e5-model"


def test_the_chat_config_carries_retrieval_budget_and_temperature_from_the_settings() -> None:
    config = build_chat_config(
        make_settings(
            retrieval_top_k=4,
            retrieval_score_threshold=0.66,
            llm_temperature=0.5,
            budget_system_tokens=700,
            budget_user_context_tokens=150,
            budget_memories_tokens=120,
            budget_history_tokens=900,
            budget_documents_tokens=3000,
            budget_answer_tokens=800,
        )
    )

    assert (config.top_k, config.score_threshold, config.temperature) == (4, 0.66, 0.5)
    limits = config.limits
    assert (limits.system, limits.user_context, limits.memories) == (700, 150, 120)
    assert (limits.history, limits.documents, limits.answer) == (900, 3000, 800)


async def test_gemini_with_an_ollama_fallback_reports_the_gemini_models() -> None:
    closers: list[Closer] = []
    llm = build_llm(
        make_settings(
            gemini_api_key="test-key-not-real",  # type: ignore[arg-type]
            llm_model_main="main-model",
            llm_model_small="small-model",
            ollama_model="local-model",
        ),
        closers,
    )

    assert llm.model_for("answer") == "main-model"
    assert llm.model_for("rewrite") == "small-model"
    assert len(closers) == 2  # the Gemini client and the Ollama client are both closed on exit
    for close in closers:
        await close()


async def test_without_a_gemini_key_ollama_is_the_primary_model() -> None:
    closers: list[Closer] = []

    llm = build_llm(make_settings(ollama_model="local-model"), closers)

    assert llm.model_for("answer") == llm.model_for("rewrite") == "local-model"
    assert len(closers) == 1
    await closers[0]()


async def test_with_no_model_configured_a_chat_fails_cleanly_instead_of_crashing() -> None:
    llm = build_llm(make_settings(), [])

    assert llm.model_for("answer") == "none"
    with pytest.raises(LlmUnavailableError):
        [event async for event in llm.stream(REQUEST)]


class StubQdrant:
    """Stands in for `AsyncQdrantClient`, whose constructor checks the server version online."""

    instances: ClassVar[list["StubQdrant"]] = []

    def __init__(
        self,
        *,
        url: str,
        api_key: str | None,
        trust_env: bool = True,
        check_compatibility: bool = True,
    ) -> None:
        self.url = url
        self.api_key = api_key
        self.trust_env = trust_env
        self.closed = False
        StubQdrant.instances.append(self)

    async def close(self) -> None:
        self.closed = True


async def test_the_runtime_is_built_without_a_model_download_and_closes_what_it_opened(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    StubQdrant.instances = []
    monkeypatch.setattr("app.adapters.vectorstore.qdrant_store.AsyncQdrantClient", StubQdrant)

    runtime = await build_chat_runtime(
        make_settings(
            embedding_backend="fake",
            ollama_model="local-model",
            qdrant_url="http://qdrant.test:6333",
            qdrant_api_key="read-only-key",  # type: ignore[arg-type]
        )
    )

    assert isinstance(runtime, ChatRuntime)
    [qdrant] = StubQdrant.instances
    assert (qdrant.url, qdrant.api_key) == ("http://qdrant.test:6333", "read-only-key")
    assert qdrant.trust_env is False  # the key never goes through a proxy from the environment
    assert len(runtime.closers) == 2  # Qdrant and Ollama
    await runtime.aclose()
    assert qdrant.closed is True


def test_the_app_builds_its_chat_service_at_start_up_and_closes_it_at_shutdown(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    events: list[str] = []
    sentinel = object()

    async def fake_close() -> None:
        events.append("closed")

    async def fake_build(settings: Settings) -> ChatRuntime:
        events.append("built")
        return ChatRuntime(sentinel, [fake_close])  # type: ignore[arg-type]

    monkeypatch.setattr("app.main.build_chat_runtime", fake_build)
    app = create_app(make_settings())

    assert not hasattr(app.state, "chat_service")
    with TestClient(app):
        assert app.state.chat_service is sentinel
        assert events == ["built"]
    assert events == ["built", "closed"]


def test_a_service_given_to_the_app_is_used_and_nothing_is_built(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    async def forbidden(settings: Settings) -> ChatRuntime:
        raise AssertionError("must not build the real chat runtime")

    monkeypatch.setattr("app.main.build_chat_runtime", forbidden)
    service = object()
    app = create_app(make_settings(), chat_service=service)  # type: ignore[arg-type]

    with TestClient(app):
        assert app.state.chat_service is service


class FlakyEmbedder:
    """Fails to load the model the first `failures` times: a cold start before the download."""

    model_name = "flaky"

    def __init__(self, failures: int) -> None:
        self.failures = failures
        self.loads = 0

    @property
    def dimension(self) -> int:
        self.loads += 1
        if self.loads <= self.failures:
            raise OSError("model files are not there yet")
        return 384


async def test_a_missing_embedding_model_does_not_stop_the_service_from_starting(
    caplog: pytest.LogCaptureFixture,
) -> None:
    embedder = FlakyEmbedder(failures=1)

    await warm_up_embedder(embedder)  # type: ignore[arg-type]

    assert embedder.loads == 1
    assert any("not available yet (OSError)" in record.getMessage() for record in caplog.records)
    assert "model files" not in caplog.text  # only the type of the error is logged


async def test_a_failed_warm_up_is_not_cached_so_the_next_load_can_succeed() -> None:
    embedder = FlakyEmbedder(failures=1)

    await warm_up_embedder(embedder)  # type: ignore[arg-type]

    assert embedder.dimension == 384


async def test_the_runtime_starts_the_warm_up_in_the_background_and_cancels_it_on_close(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    StubQdrant.instances = []
    monkeypatch.setattr("app.adapters.vectorstore.qdrant_store.AsyncQdrantClient", StubQdrant)

    runtime = await build_chat_runtime(make_settings(embedding_backend="fake"))

    assert runtime.warm_up is not None
    await runtime.aclose()
    await asyncio.sleep(0)
    assert runtime.warm_up.done()


async def test_settings_that_can_stay_silent_longer_than_the_api_waits_are_warned_about(
    monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    StubQdrant.instances = []
    monkeypatch.setattr("app.adapters.vectorstore.qdrant_store.AsyncQdrantClient", StubQdrant)

    runtime = await build_chat_runtime(
        make_settings(embedding_backend="fake", ollama_model="llama")
    )
    await runtime.aclose()

    assert any("the API waits" in record.getMessage() for record in caplog.records)


async def test_the_default_gemini_settings_do_not_trigger_that_warning(
    monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    StubQdrant.instances = []
    monkeypatch.setattr("app.adapters.vectorstore.qdrant_store.AsyncQdrantClient", StubQdrant)

    runtime = await build_chat_runtime(
        make_settings(
            embedding_backend="fake",
            gemini_api_key="g" * 20,
            llm_model_main="m",
            llm_model_small="s",
            ollama_model="llama",
        )
    )
    await runtime.aclose()

    assert not any("the API waits" in record.getMessage() for record in caplog.records)
