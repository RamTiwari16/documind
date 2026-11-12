"""The RabbitMQ adapters, against stand-ins for aio-pika (a real broker: integration suite)."""

import json
import uuid
from collections.abc import Mapping
from dataclasses import dataclass, field
from typing import Any, cast

import pytest
from aio_pika import DeliveryMode
from aio_pika.abc import AbstractChannel

from app.adapters.messaging.consumer import ATTEMPT_HEADER, attempt_of, settle
from app.adapters.messaging.publisher import AioPikaPublisher
from app.adapters.messaging.topology import declare_topology
from app.core.messages import DocumentFailed, DocumentIngested
from app.core.topology import (
    CORRELATION_HEADER,
    DEAD_LETTER_EXCHANGE,
    EXCHANGE,
    INGESTION_QUEUE,
    ROUTING_DELETED,
    ROUTING_FAILED,
    ROUTING_INGESTED,
    ROUTING_UPLOADED,
    STATUS_QUEUE,
)
from app.services.ingestion_handler import Outcome, Settlement

DOCUMENT = uuid.UUID("5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11")


@dataclass
class FakeMessage:
    body: bytes = b'{"documentId": "x"}'
    routing_key: str | None = ROUTING_UPLOADED
    headers: dict[str, Any] = field(default_factory=dict)
    log: list[str] = field(default_factory=list)

    async def ack(self) -> None:
        self.log.append("ack")

    async def reject(self, requeue: bool = False) -> None:
        self.log.append(f"reject(requeue={requeue})")


class FakeHandler:
    def __init__(self, outcome: Outcome | Exception) -> None:
        self.outcome = outcome
        self.calls: list[dict[str, Any]] = []

    async def handle(
        self, routing_key: str, body: bytes, *, attempt: int, header_correlation_id: str | None
    ) -> Outcome:
        self.calls.append(
            {
                "routing_key": routing_key,
                "body": body,
                "attempt": attempt,
                "cid": header_correlation_id,
            }
        )
        if isinstance(self.outcome, Exception):
            raise self.outcome
        return self.outcome


class Recorder:
    """Collects sleeps and republished messages in the order they happen."""

    def __init__(self, message: FakeMessage) -> None:
        self.message = message
        self.republished: list[tuple[bytes, str, dict[str, Any]]] = []
        self.fail_republish: Exception | None = None

    async def sleep(self, seconds: float) -> None:
        self.message.log.append(f"sleep({seconds})")

    async def republish(self, body: bytes, routing_key: str, headers: dict[str, Any]) -> None:
        if self.fail_republish:
            raise self.fail_republish
        self.message.log.append("republish")
        self.republished.append((body, routing_key, headers))


# --- attempts ----------------------------------------------------------------------------------


@pytest.mark.parametrize(
    ("headers", "expected"),
    [
        ({}, 1),
        ({ATTEMPT_HEADER: 2}, 2),
        ({ATTEMPT_HEADER: 3}, 3),
        ({ATTEMPT_HEADER: 0}, 1),
        ({ATTEMPT_HEADER: -4}, 1),
        ({ATTEMPT_HEADER: "2"}, 1),
        ({ATTEMPT_HEADER: None}, 1),
        ({ATTEMPT_HEADER: True}, 1),
        ({ATTEMPT_HEADER: 10**9}, 1),
    ],
)
def test_the_attempt_comes_from_our_own_header_and_is_never_nonsense(
    headers: Mapping[str, Any], expected: int
) -> None:
    assert attempt_of(headers) == expected


# --- settling ----------------------------------------------------------------------------------


async def test_an_acknowledged_outcome_acknowledges_the_message() -> None:
    message = FakeMessage(headers={CORRELATION_HEADER: "corr-1", ATTEMPT_HEADER: 2})
    recorder = Recorder(message)
    handler = FakeHandler(Outcome(Settlement.ACK))

    await settle(message, handler, recorder.republish, sleep=recorder.sleep)

    assert message.log == ["ack"]
    assert handler.calls == [
        {"routing_key": ROUTING_UPLOADED, "body": message.body, "attempt": 2, "cid": "corr-1"}
    ]


async def test_a_dead_letter_outcome_rejects_without_requeue() -> None:
    message = FakeMessage()
    recorder = Recorder(message)

    await settle(
        message,
        FakeHandler(Outcome(Settlement.DEAD_LETTER)),
        recorder.republish,
        sleep=recorder.sleep,
    )

    assert message.log == ["reject(requeue=False)"]


async def test_a_retry_waits_republishes_with_the_next_attempt_and_only_then_acknowledges() -> None:
    message = FakeMessage(headers={CORRELATION_HEADER: "corr-1", "x-other": "kept"})
    recorder = Recorder(message)

    await settle(
        message,
        FakeHandler(Outcome(Settlement.RETRY, delay_seconds=4.0)),
        recorder.republish,
        sleep=recorder.sleep,
    )

    assert message.log == ["sleep(4.0)", "republish", "ack"]
    [(body, routing_key, headers)] = recorder.republished
    assert body == message.body
    assert routing_key == ROUTING_UPLOADED
    assert headers == {CORRELATION_HEADER: "corr-1", "x-other": "kept", ATTEMPT_HEADER: 2}


async def test_the_original_is_not_acknowledged_if_the_retry_could_not_be_published() -> None:
    message = FakeMessage()
    recorder = Recorder(message)
    recorder.fail_republish = ConnectionError("broker down")

    with pytest.raises(ConnectionError):
        await settle(
            message,
            FakeHandler(Outcome(Settlement.RETRY, delay_seconds=1.0)),
            recorder.republish,
            sleep=recorder.sleep,
        )

    assert "ack" not in message.log  # the broker will redeliver it


async def test_a_bug_in_the_handler_dead_letters_the_message_instead_of_losing_it() -> None:
    message = FakeMessage()
    recorder = Recorder(message)

    await settle(
        message, FakeHandler(RuntimeError("bug")), recorder.republish, sleep=recorder.sleep
    )

    assert message.log == ["reject(requeue=False)"]


# --- publishing --------------------------------------------------------------------------------


class FakeExchange:
    def __init__(self) -> None:
        self.published: list[tuple[Any, str, bool]] = []

    async def publish(
        self, message: Any, routing_key: str, *, mandatory: bool = True, **_: Any
    ) -> None:
        self.published.append((message, routing_key, mandatory))


async def test_an_ingested_event_is_published_as_persistent_camel_case_json() -> None:
    exchange = FakeExchange()
    publisher = AioPikaPublisher(cast(Any, exchange))

    await publisher.publish_ingested(
        DocumentIngested(document_id=DOCUMENT, chunk_count=7, injection_flags=["role_override"]),
        "corr-3",
    )

    [(message, routing_key, mandatory)] = exchange.published
    assert routing_key == ROUTING_INGESTED
    assert mandatory is True  # an unroutable result must not vanish silently
    assert json.loads(message.body) == {
        "documentId": str(DOCUMENT),
        "chunkCount": 7,
        "injectionFlags": ["role_override"],
    }
    assert message.content_type == "application/json"
    assert message.delivery_mode == DeliveryMode.PERSISTENT
    assert message.headers[CORRELATION_HEADER] == "corr-3"


async def test_a_failed_event_is_published_with_its_code() -> None:
    exchange = FakeExchange()
    publisher = AioPikaPublisher(cast(Any, exchange))

    await publisher.publish_failed(
        DocumentFailed(
            document_id=DOCUMENT,
            error_code="Pdf.Encrypted",
            message="The PDF is password protected.",
        ),
        None,
    )

    [(message, routing_key, _)] = exchange.published
    assert routing_key == ROUTING_FAILED
    assert json.loads(message.body)["errorCode"] == "Pdf.Encrypted"
    assert CORRELATION_HEADER not in (message.headers or {})


async def test_a_republished_message_keeps_its_body_key_and_headers() -> None:
    exchange = FakeExchange()
    publisher = AioPikaPublisher(cast(Any, exchange))

    await publisher.republish(
        b"payload", ROUTING_DELETED, {CORRELATION_HEADER: "c", ATTEMPT_HEADER: 2}
    )

    [(message, routing_key, _)] = exchange.published
    assert (message.body, routing_key) == (b"payload", ROUTING_DELETED)
    assert message.headers == {CORRELATION_HEADER: "c", ATTEMPT_HEADER: 2}
    assert message.delivery_mode == DeliveryMode.PERSISTENT


# --- topology ----------------------------------------------------------------------------------


class FakeQueue:
    def __init__(self, name: str, arguments: dict[str, Any] | None, log: list[Any]) -> None:
        self.name = name
        self.arguments = arguments
        self._log = log

    async def bind(self, exchange: Any, routing_key: str) -> None:
        self._log.append(("bind", self.name, getattr(exchange, "name", exchange), routing_key))


class FakeExchangeHandle:
    def __init__(self, name: str) -> None:
        self.name = name


class FakeChannel:
    def __init__(self) -> None:
        self.log: list[Any] = []

    async def declare_exchange(
        self, name: str, type: Any, *, durable: bool, **_: Any
    ) -> FakeExchangeHandle:
        self.log.append(("exchange", name, str(getattr(type, "value", type)), durable))
        return FakeExchangeHandle(name)

    async def declare_queue(
        self, name: str, *, durable: bool, arguments: dict[str, Any] | None = None, **_: Any
    ) -> FakeQueue:
        self.log.append(("queue", name, durable, arguments))
        return FakeQueue(name, arguments, self.log)


async def test_the_topology_matches_adr_007() -> None:
    channel = FakeChannel()

    exchange = await declare_topology(cast(AbstractChannel, channel))

    assert exchange.name == EXCHANGE  # type: ignore[attr-defined]
    log = channel.log
    assert ("exchange", EXCHANGE, "topic", True) in log
    assert ("exchange", DEAD_LETTER_EXCHANGE, "direct", True) in log

    for queue, keys in (
        (INGESTION_QUEUE, [ROUTING_UPLOADED, ROUTING_DELETED]),
        (STATUS_QUEUE, [ROUTING_INGESTED, ROUTING_FAILED]),
    ):
        declared = next(e for e in log if e[:2] == ("queue", queue))
        assert declared[2] is True  # durable
        assert declared[3] == {
            "x-queue-type": "quorum",
            "x-dead-letter-exchange": DEAD_LETTER_EXCHANGE,
            "x-dead-letter-routing-key": queue,
            "x-delivery-limit": 3,
        }
        for key in keys:
            assert ("bind", queue, EXCHANGE, key) in log
        # the dead-letter queue: bound to the dead-letter exchange by the work queue's name,
        # and with no dead-lettering of its own
        dlq = next(e for e in log if e[:2] == ("queue", f"{queue}.dlq"))
        assert dlq[3] == {"x-queue-type": "quorum"}
        assert ("bind", f"{queue}.dlq", DEAD_LETTER_EXCHANGE, queue) in log
