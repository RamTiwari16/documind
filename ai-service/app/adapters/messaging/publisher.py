"""Publishes events and retries to the `documind.events` exchange.

Messages are persistent JSON with the correlation id in a header. `mandatory=True` makes the broker
return a message that matches no queue. aio-pika raises that as `DeliveryError` ONLY on a channel
opened with `on_return_raises=True` (its default is to drop it silently); `worker.run` opens it that
way, and an integration test pins the behaviour: a result that nobody can receive must fail loudly,
not vanish."""

from typing import Any

from aio_pika import DeliveryMode, Message
from aio_pika.abc import AbstractExchange

from app.core.messages import DocumentFailed, DocumentIngested
from app.core.topology import CORRELATION_HEADER, ROUTING_FAILED, ROUTING_INGESTED


class AioPikaPublisher:
    def __init__(self, exchange: AbstractExchange) -> None:
        self._exchange = exchange

    async def publish_ingested(self, event: DocumentIngested, correlation_id: str | None) -> None:
        await self._publish(
            event.model_dump_json(by_alias=True).encode(), ROUTING_INGESTED, correlation_id
        )

    async def publish_failed(self, event: DocumentFailed, correlation_id: str | None) -> None:
        await self._publish(
            event.model_dump_json(by_alias=True).encode(), ROUTING_FAILED, correlation_id
        )

    async def republish(self, body: bytes, routing_key: str, headers: dict[str, Any]) -> None:
        """Puts a message back on the exchange (a retry): same body and key, headers as given."""
        message = Message(
            body,
            headers=headers,
            content_type="application/json",
            delivery_mode=DeliveryMode.PERSISTENT,
        )
        await self._exchange.publish(message, routing_key, mandatory=True)

    async def _publish(self, body: bytes, routing_key: str, correlation_id: str | None) -> None:
        headers: dict[str, Any] = {CORRELATION_HEADER: correlation_id} if correlation_id else {}
        await self.republish(body, routing_key, headers)
