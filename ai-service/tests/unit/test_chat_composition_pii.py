"""M5 P8 and P12: wiring of the PII detector (no network: Qdrant, Presidio and the orchestrator are
stand-ins; nothing is called).

`build_chat_runtime` builds the detector eagerly, from `app.chat_composition.PresidioDetector`, and
gives the one instance to the orchestrator. If the detector cannot be built the service refuses to
start (fail closed: there is no silent unmasked mode). `build_chat_config` carries
`PII_MASK_ANSWERS` as `ChatConfig.mask_answers`.
"""

from typing import Any, ClassVar

import pytest
from fastapi.testclient import TestClient

from app.chat_composition import build_chat_config, build_chat_runtime
from app.config import Settings
from app.main import create_app
from tests.conftest import TEST_API_KEY


def make_settings(**changes: object) -> Settings:
    return Settings(
        _env_file=None,
        internal_api_key=TEST_API_KEY,
        embedding_backend="fake",
        **changes,  # type: ignore[arg-type]
    )


class StubDetector:
    """Stands in for `PresidioDetector`: records that it was built, finds nothing."""

    instances: ClassVar[list["StubDetector"]] = []

    def __init__(self, *args: object, **kwargs: object) -> None:
        StubDetector.instances.append(self)

    def find(self, text: str) -> list[object]:
        return []


class StubQdrant:
    instances: ClassVar[list["StubQdrant"]] = []

    def __init__(
        self,
        *,
        url: str,
        api_key: str | None,
        trust_env: bool = True,
        check_compatibility: bool = True,
    ) -> None:
        self.closed = False
        StubQdrant.instances.append(self)

    async def close(self) -> None:
        self.closed = True


class RecordingOrchestrator:
    """Stands in for `ChatOrchestrator`: keeps what it was built with."""

    def __init__(self, **kwargs: Any) -> None:
        self.kwargs = kwargs


@pytest.fixture(autouse=True)
def stand_ins(monkeypatch: pytest.MonkeyPatch) -> None:
    StubDetector.instances = []
    StubQdrant.instances = []
    monkeypatch.setattr("app.adapters.vectorstore.qdrant_store.AsyncQdrantClient", StubQdrant)
    monkeypatch.setattr("app.chat_composition.PresidioDetector", StubDetector)
    monkeypatch.setattr("app.chat_composition.ChatOrchestrator", RecordingOrchestrator)


async def test_the_detector_is_built_once_while_the_runtime_is_built() -> None:
    runtime = await build_chat_runtime(make_settings())

    assert len(StubDetector.instances) == 1  # eager: not on the first question
    await runtime.aclose()


async def test_the_orchestrator_gets_that_same_detector() -> None:
    runtime = await build_chat_runtime(make_settings())

    [detector] = StubDetector.instances
    handed_over = runtime.orchestrator.kwargs.values()  # type: ignore[attr-defined]
    assert any(value is detector for value in handed_over)
    await runtime.aclose()


@pytest.mark.parametrize("failure", [RuntimeError("no analyzer"), OSError("a model is missing")])
async def test_a_detector_that_cannot_be_built_stops_the_runtime_from_being_built(
    monkeypatch: pytest.MonkeyPatch, failure: Exception
) -> None:
    def broken(*args: object, **kwargs: object) -> None:
        raise failure

    monkeypatch.setattr("app.chat_composition.PresidioDetector", broken)

    with pytest.raises((RuntimeError, OSError)):
        await build_chat_runtime(make_settings())

    assert all(client.closed for client in StubQdrant.instances)  # nothing is left open


def test_the_service_refuses_to_start_when_the_detector_cannot_be_built(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def broken(*args: object, **kwargs: object) -> None:
        raise RuntimeError("no analyzer")

    monkeypatch.setattr("app.chat_composition.PresidioDetector", broken)
    app = create_app(make_settings())

    with pytest.raises((RuntimeError, OSError)), TestClient(app):
        pytest.fail("the app started without a PII detector")


def test_the_service_starts_and_serves_health_with_a_working_detector() -> None:
    app = create_app(make_settings())

    with TestClient(app) as client:
        assert client.get("/health").status_code == 200
        assert isinstance(app.state.chat_service, RecordingOrchestrator)


def test_answer_masking_is_on_by_default_and_follows_the_setting() -> None:
    assert build_chat_config(make_settings()).mask_answers is True
    assert build_chat_config(make_settings(pii_mask_answers=True)).mask_answers is True
    assert build_chat_config(make_settings(pii_mask_answers=False)).mask_answers is False


async def test_the_orchestrator_is_built_with_the_masking_setting() -> None:
    runtime = await build_chat_runtime(make_settings(pii_mask_answers=False))

    assert runtime.orchestrator.kwargs["config"].mask_answers is False  # type: ignore[attr-defined]
    await runtime.aclose()
