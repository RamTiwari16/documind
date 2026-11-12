"""Names on the broker (ADR-007). The .NET API declares the same names; both sides declare
them idempotently."""

EXCHANGE = "documind.events"
DEAD_LETTER_EXCHANGE = "documind.events.dlx"

ROUTING_UPLOADED = "document.uploaded"
ROUTING_DELETED = "document.deleted"
ROUTING_INGESTED = "document.ingested"
ROUTING_FAILED = "document.failed"

INGESTION_QUEUE = "documind.ingestion"
STATUS_QUEUE = "documind.api.status"

MAX_DELIVERY_ATTEMPTS = 3

CORRELATION_HEADER = "correlation-id"
