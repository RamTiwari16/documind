import copy
import json
import logging
import sys
from contextvars import ContextVar
from datetime import UTC, datetime

from app.adapters.pii.base import PiiDetector
from app.core.pii import mask
from app.correlation import correlation_id_var

UVICORN_LOGGERS = ("uvicorn", "uvicorn.error", "uvicorn.access")
# Presidio logs at INFO on every analysis ("Fetching all recognizers ..."): with this service
# analysing every log line that would be a log line per log line.
QUIET_LOGGERS = ("presidio-analyzer",)

# What a log line says when it could not be checked for personal identifiers (the detector failed
# or the message could not be formatted): fail closed, nothing of the original is written.
WITHHELD_MESSAGE = "[log line withheld: it could not be checked for personal data]"

# True while `PiiLogFilter` is inside the detector. A line logged by the detector itself (it
# does) reaches the filter again and would start another analysis, without end.
_inside_filter: ContextVar[bool] = ContextVar("pii_log_filter_active", default=False)


class JsonFormatter(logging.Formatter):
    """One JSON object per line, so log shippers never have to guess where a record ends."""

    def format(self, record: logging.LogRecord) -> str:
        payload = {
            "timestamp": datetime.fromtimestamp(record.created, tz=UTC).isoformat(),
            "level": record.levelname,
            "logger": record.name,
            "message": record.getMessage(),
        }
        if (correlation_id := correlation_id_var.get()) is not None:
            payload["correlationId"] = correlation_id
        if record.exc_info:
            payload["exception"] = self.formatException(record.exc_info)
        elif record.exc_text:  # already formatted, and masked, by `PiiLogFilter`
            payload["exception"] = record.exc_text
        return json.dumps(payload, ensure_ascii=False)


class PiiLogFilter(logging.Filter):
    """Masks Aadhaar, PAN, e-mail and phone values in the message and the exception text of every
    log record before a handler writes it (ADR-018).

    The record itself is left as it is (other handlers see the original): the handler is given a
    masked copy. A line is never dropped, with one exception: a line logged by the detector itself
    while it is analysing another line cannot be checked without recursing, so it is dropped. When
    the detector fails, or the message cannot be formatted, the line is kept but its text and
    exception are replaced by `WITHHELD_MESSAGE`: nothing is written unchecked."""

    def __init__(self, detector: PiiDetector) -> None:
        super().__init__()
        self._detector = detector
        self._formatter = logging.Formatter()

    def filter(self, record: logging.LogRecord) -> bool | logging.LogRecord:
        if _inside_filter.get():
            return False
        token = _inside_filter.set(True)
        try:
            return self._masked_copy(record)
        finally:
            _inside_filter.reset(token)

    def _masked_copy(self, record: logging.LogRecord) -> logging.LogRecord:
        safe = copy.copy(record)
        try:
            message = mask(record.getMessage(), self._detector)
            exception = self._masked_exception(record)
        except Exception:  # whatever went wrong: write nothing of the original
            message, exception = WITHHELD_MESSAGE, None
        safe.msg, safe.args = message, None
        safe.exc_info, safe.exc_text = None, exception
        return safe

    def _masked_exception(self, record: logging.LogRecord) -> str | None:
        if record.exc_info:
            text: str | None = self._formatter.formatException(record.exc_info)
        else:
            text = record.exc_text
        return mask(text, self._detector) if text else None


def configure_logging(level: str, detector: PiiDetector | None = None) -> None:
    """JSON lines on stdout for every logger. With a `detector` every line is also masked. Calling
    it again replaces the handler, so there is always exactly one handler and one filter."""
    handler = logging.StreamHandler(sys.stdout)
    handler.setFormatter(JsonFormatter())
    if detector is not None:
        handler.addFilter(PiiLogFilter(detector))

    root = logging.getLogger()
    root.handlers[:] = [handler]
    root.setLevel(level)

    for name in UVICORN_LOGGERS:
        logger = logging.getLogger(name)
        logger.handlers.clear()
        logger.propagate = True
    for name in QUIET_LOGGERS:
        logging.getLogger(name).setLevel(logging.WARNING)
