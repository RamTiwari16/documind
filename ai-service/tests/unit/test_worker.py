import asyncio
import logging
from collections.abc import Callable
from typing import Any, cast

import pytest
from qdrant_client import AsyncQdrantClient

from app import worker
from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.embeddings.local_e5 import LocalE5Embedder
from app.adapters.extraction.sandboxed import SandboxedExtractor
from app.config import WorkerSettings
from app.core.topology import INGESTION_QUEUE

BROKER_PASSWORD = "broker-password-sentinel"


def _settings(**changes: Any) -> WorkerSettings:
    values: dict[str, Any] = {
        "rabbitmq_user": "documind",
        "rabbitmq_password": BROKER_PASSWORD,
        "embedding_backend": "fake",
    }
    values.update(changes)
    return WorkerSettings(_env_file=None, **values)


# --- doubles for the aio-pika connection -------------------------------------------------------


class FakeQueue:
    def __init__(self, log: list[str]) -> None:
        self._log = log
        self.callback: Callable[[Any], Any] | None = None

    async def consume(self, callback: Callable[[Any], Any]) -> str:
        self.callback = callback
        self._log.append("consume")
        return "tag-1"

    async def cancel(self, tag: str) -> None:
        self._log.append(f"cancel({tag})")


class FakeChannel:
    def __init__(self, log: list[str]) -> None:
        self._log = log
        self.queue = FakeQueue(log)
        self.requested_queues: list[str] = []

    async def set_qos(self, prefetch_count: int) -> None:
        self._log.append(f"qos({prefetch_count})")

    async def get_queue(self, name: str, *, ensure: bool = True) -> FakeQueue:
        self.requested_queues.append(name)
        return self.queue


class FakeConnection:
    def __init__(self) -> None:
        self.log: list[str] = []
        self.channel_ = FakeChannel(self.log)
        self.channel_kwargs: dict[str, Any] = {}

    async def channel(self, **kwargs: Any) -> FakeChannel:
        self.channel_kwargs = kwargs
        return self.channel_

    async def close(self) -> None:
        self.log.append("close")


class FakePublisher:
    async def republish(self, body: bytes, routing_key: str, headers: dict[str, Any]) -> None:
        return None

    async def publish_ingested(self, event: Any, correlation_id: str | None) -> None:
        return None

    async def publish_failed(self, event: Any, correlation_id: str | None) -> None:
        return None


@pytest.fixture
def wired(monkeypatch: pytest.MonkeyPatch) -> dict[str, Any]:
    """Replaces topology declaration and the settle step; records how `run` used the connection."""
    state: dict[str, Any] = {"connection": FakeConnection(), "connect_kwargs": {}, "settled": []}

    async def declare_topology(channel: Any) -> str:
        state["connection"].log.append("topology")
        return "exchange"

    async def settle(message: Any, handler: Any, republish: Any) -> None:
        state["settled"].append((message, handler))

    monkeypatch.setattr(worker, "declare_topology", declare_topology)
    monkeypatch.setattr(worker, "settle", settle)
    monkeypatch.setattr(worker, "AioPikaPublisher", lambda exchange: FakePublisher())
    return state


def _connect(state: dict[str, Any]) -> Callable[..., Any]:
    async def connect(**kwargs: Any) -> FakeConnection:
        state["connect_kwargs"] = kwargs
        return cast(FakeConnection, state["connection"])

    return connect


async def _run_until_started_then_stop(state: dict[str, Any], settings: WorkerSettings) -> None:
    stop = asyncio.Event()
    task = asyncio.create_task(worker.run(stop, settings, connect=_connect(state)))
    for _ in range(50):
        if "consume" in state["connection"].log:
            break
        await asyncio.sleep(0.01)
    assert "consume" in state["connection"].log, "the worker never started consuming"
    stop.set()
    await asyncio.wait_for(task, timeout=2)


# --- the worker --------------------------------------------------------------------------------


async def test_the_worker_consumes_the_ingestion_queue_one_message_at_a_time_and_stops_cleanly(
    wired: dict[str, Any],
) -> None:
    await _run_until_started_then_stop(wired, _settings())

    connection: FakeConnection = wired["connection"]
    assert connection.log == ["qos(1)", "topology", "consume", "cancel(tag-1)", "close"]
    assert connection.channel_.requested_queues == [INGESTION_QUEUE]
    # aio-pika drops a returned (unroutable) message silently unless the channel is opened like
    # this.
    assert connection.channel_kwargs == {"on_return_raises": True}
    assert wired["connect_kwargs"] == {
        "host": "localhost",
        "port": 5672,
        "login": "documind",
        "password": BROKER_PASSWORD,
        "virtualhost": "/",
    }


async def test_a_delivered_message_is_handed_to_settle_with_the_handler(
    wired: dict[str, Any],
) -> None:
    stop = asyncio.Event()
    task = asyncio.create_task(worker.run(stop, _settings(), connect=_connect(wired)))
    for _ in range(50):
        if wired["connection"].channel_.queue.callback:
            break
        await asyncio.sleep(0.01)

    await wired["connection"].channel_.queue.callback("a message")
    stop.set()
    await asyncio.wait_for(task, timeout=2)

    [(message, handler)] = wired["settled"]
    assert message == "a message"
    assert type(handler).__name__ == "IngestionMessageHandler"


async def _start_with_a_blocked_message(
    wired: dict[str, Any], monkeypatch: pytest.MonkeyPatch, settings: WorkerSettings
) -> tuple[asyncio.Event, asyncio.Task[None], asyncio.Event]:
    """A worker busy with one message (blocked until `release` is set) when `stop` is set."""
    release = asyncio.Event()
    started = asyncio.Event()

    async def slow_settle(message: Any, handler: Any, republish: Any) -> None:
        started.set()
        await release.wait()

    monkeypatch.setattr(worker, "settle", slow_settle)
    stop = asyncio.Event()
    task = asyncio.create_task(worker.run(stop, settings, connect=_connect(wired)))
    for _ in range(50):
        if wired["connection"].channel_.queue.callback:
            break
        await asyncio.sleep(0.01)
    asyncio.create_task(wired["connection"].channel_.queue.callback("busy"))  # noqa: RUF006
    await asyncio.wait_for(started.wait(), timeout=2)
    stop.set()
    await asyncio.sleep(0.1)
    return stop, task, release


async def test_a_stopping_worker_finishes_the_message_it_is_working_on_before_closing(
    wired: dict[str, Any], monkeypatch: pytest.MonkeyPatch
) -> None:
    _, task, release = await _start_with_a_blocked_message(wired, monkeypatch, _settings())

    assert not task.done()  # still waiting for the message
    assert "close" not in wired["connection"].log

    release.set()
    await asyncio.wait_for(task, timeout=2)
    assert wired["connection"].log[-1] == "close"


async def test_a_stopping_worker_gives_up_on_a_message_that_outlasts_the_grace_period(
    wired: dict[str, Any], monkeypatch: pytest.MonkeyPatch
) -> None:
    _, task, release = await _start_with_a_blocked_message(
        wired, monkeypatch, _settings(shutdown_grace_seconds=0.05)
    )

    await asyncio.wait_for(task, timeout=2)  # finishes although the message never did

    assert wired["connection"].log[-1] == "close"
    release.set()


@pytest.mark.parametrize(
    "missing",
    [
        {"rabbitmq_user": None},
        {"rabbitmq_password": None},
        {"rabbitmq_user": None, "rabbitmq_password": None},
    ],
)
async def test_the_worker_refuses_to_start_without_a_broker_login(missing: dict[str, Any]) -> None:
    connected: list[bool] = []

    async def connect(**kwargs: Any) -> Any:
        connected.append(True)

    with pytest.raises(worker.WorkerConfigurationError, match="RABBITMQ_USER"):
        await worker.run(asyncio.Event(), _settings(**missing), connect=connect)

    assert connected == []


async def test_a_configuration_error_never_contains_the_password() -> None:
    with pytest.raises(worker.WorkerConfigurationError) as error:
        await worker.run(asyncio.Event(), _settings(rabbitmq_user=None))

    assert BROKER_PASSWORD not in str(error.value)


def test_the_embedding_backend_setting_chooses_the_embedder() -> None:
    assert isinstance(worker.build_embedder(_settings(embedding_backend="fake")), FakeEmbedder)
    real = worker.build_embedder(_settings(embedding_backend="e5", embedding_model="some/model"))
    assert isinstance(real, LocalE5Embedder)
    assert real.model_name == "some/model"


def test_the_fake_embedder_has_the_size_of_the_real_model() -> None:
    assert worker.build_embedder(_settings(embedding_backend="fake")).dimension == 384


# --- process entry points ----------------------------------------------------------------------


async def test_serve_runs_the_worker_with_a_stop_event(monkeypatch: pytest.MonkeyPatch) -> None:
    received: list[asyncio.Event] = []

    async def fake_run(stop: asyncio.Event) -> None:
        received.append(stop)

    monkeypatch.setattr(worker, "run", fake_run)

    await worker._serve()

    assert len(received) == 1
    assert not received[0].is_set()


@pytest.mark.usefixtures("restore_logging")
def test_main_configures_logging_and_starts_the_event_loop(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("LOG_LEVEL", "ERROR")
    started: list[bool] = []
    monkeypatch.setattr(worker, "_serve", lambda: started.append(True))
    monkeypatch.setattr(worker.asyncio, "run", lambda coroutine: None)

    worker.main()

    assert started == [True]
    assert logging.getLogger().level == logging.ERROR


def test_the_worker_hands_its_time_memory_and_size_limits_to_the_pdf_extractor() -> None:
    settings = _settings(
        pdf_timeout_seconds=7.0, pdf_memory_limit_mb=123, max_pdf_pages=9, max_pdf_chars=4321
    )

    service = worker.build_service(
        settings,
        embedder=FakeEmbedder(dimension=4),
        qdrant=AsyncQdrantClient(":memory:"),
        publisher=FakePublisher(),
    )

    extractor = service._extractor
    assert isinstance(extractor, SandboxedExtractor)
    assert extractor._timeout == 7.0
    assert extractor._arguments == ["9", "4321", "123"]
