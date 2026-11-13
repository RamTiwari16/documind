"""Moves messages from the broker through the handler and applies its decision (ADR-007).

All judgement lives in `IngestionMessageHandler`; this module only does what the broker needs:

* ACK: acknowledge.
* DEAD_LETTER: reject without requeue, so the dead-letter exchange routes it to the `.dlq` queue.
* RETRY: wait (the unacknowledged message holds this consumer back, which is the backoff), publish
  the same message again with `x-attempt` one higher, and only then acknowledge the original. A
  crash between the two steps leaves two copies, which is harmless: ingestion is idempotent.

Attempts are counted in our own header because, since RabbitMQ 4.3, a `basic.nack` requeue does not
raise `x-delivery-count`; counting there would never reach the limit.
"""

import asyncio
import logging
from collections.abc import Awaitable, Callable, Mapping
from typing import Any, Protocol

from app.core.topology import CORRELATION_HEADER
from app.services.ingestion_handler import Outcome, Settlement

logger = logging.getLogger(__name__)

ATTEMPT_HEADER = "x-attempt"
MAX_PLAUSIBLE_ATTEMPT = 1000

Republish = Callable[[bytes, str, dict[str, Any]], Awaitable[None]]
Sleep = Callable[[float], Awaitable[None]]


class IncomingMessage(Protocol):
    """The part of aio-pika's `IncomingMessage` that is used here."""

    @property
    def body(self) -> bytes: ...

    @property
    def routing_key(self) -> str | None: ...

    @property
    def headers(self) -> Mapping[str, Any]: ...

    async def ack(self) -> None: ...

    async def reject(self, requeue: bool = False) -> None: ...


class MessageHandler(Protocol):
    async def handle(
        self, routing_key: str, body: bytes, *, attempt: int, header_correlation_id: str | None
    ) -> Outcome: ...


def attempt_of(headers: Mapping[str, Any]) -> int:
    """The delivery attempt (1 for a first one). Anything but a sane integer counts as 1."""
    value = headers.get(ATTEMPT_HEADER)
    if (
        isinstance(value, int)
        and not isinstance(value, bool)
        and 1 <= value <= MAX_PLAUSIBLE_ATTEMPT
    ):
        return value
    return 1


async def settle(
    message: IncomingMessage,
    handler: MessageHandler,
    republish: Republish,
    *,
    sleep: Sleep = asyncio.sleep,
) -> None:
    attempt = attempt_of(message.headers)
    correlation = message.headers.get(CORRELATION_HEADER)
    try:
        outcome = await handler.handle(
            message.routing_key or "",
            message.body,
            attempt=attempt,
            header_correlation_id=correlation if isinstance(correlation, str) else None,
        )
    except Exception as exc:  # the handler is meant not to raise; if it does, keep the message
        logger.error("the message handler failed unexpectedly: %s", type(exc).__name__)
        outcome = Outcome(Settlement.DEAD_LETTER)

    if outcome.settlement is Settlement.ACK:
        await message.ack()
    elif outcome.settlement is Settlement.DEAD_LETTER:
        await message.reject(requeue=False)
    else:
        await sleep(outcome.delay_seconds)
        headers = {**message.headers, ATTEMPT_HEADER: attempt + 1}
        await republish(message.body, message.routing_key or "", headers)
        await message.ack()
