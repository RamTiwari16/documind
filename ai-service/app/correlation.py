"""The correlation id of the message being handled (spec 7: it appears in every log line)."""

from contextvars import ContextVar

correlation_id_var: ContextVar[str | None] = ContextVar("correlation_id", default=None)
