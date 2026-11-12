"""Declares the exchanges and queues of ADR-007 (idempotent: the worker and the API both run it).

Every work queue is a quorum queue with a dead-letter exchange; its dead-letter queue is bound
by the work queue's own name. `x-delivery-limit` is only a backstop against crash loops (the
attempts of a failing message are counted by our own header, see consumer.py). The .NET API
declares the same arguments: if the two ever differ the broker refuses the declaration.
"""

from aio_pika import ExchangeType
from aio_pika.abc import AbstractChannel, AbstractExchange

from app.core.topology import (
    DEAD_LETTER_EXCHANGE,
    EXCHANGE,
    INGESTION_QUEUE,
    MAX_DELIVERY_ATTEMPTS,
    ROUTING_DELETED,
    ROUTING_FAILED,
    ROUTING_INGESTED,
    ROUTING_UPLOADED,
    STATUS_QUEUE,
)

QUEUE_BINDINGS: dict[str, tuple[str, ...]] = {
    INGESTION_QUEUE: (ROUTING_UPLOADED, ROUTING_DELETED),
    STATUS_QUEUE: (ROUTING_INGESTED, ROUTING_FAILED),
}


async def declare_topology(channel: AbstractChannel) -> AbstractExchange:
    exchange = await channel.declare_exchange(EXCHANGE, ExchangeType.TOPIC, durable=True)
    dead_letter_exchange = await channel.declare_exchange(
        DEAD_LETTER_EXCHANGE, ExchangeType.DIRECT, durable=True
    )

    for name, routing_keys in QUEUE_BINDINGS.items():
        queue = await channel.declare_queue(
            name,
            durable=True,
            arguments={
                "x-queue-type": "quorum",
                "x-dead-letter-exchange": DEAD_LETTER_EXCHANGE,
                "x-dead-letter-routing-key": name,
                "x-delivery-limit": MAX_DELIVERY_ATTEMPTS,
            },
        )
        for routing_key in routing_keys:
            await queue.bind(exchange, routing_key)

        dead_letters = await channel.declare_queue(
            f"{name}.dlq", durable=True, arguments={"x-queue-type": "quorum"}
        )
        await dead_letters.bind(dead_letter_exchange, name)

    return exchange
