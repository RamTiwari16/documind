"""What to do with one message from the broker: parse it, run it, decide (ADR-007).

The broker adapter only moves bytes and applies the `Outcome`. Everything that can be wrong is
decided here, where it can be tested without a broker:

* A message that cannot be read goes to the dead-letter queue (there is nobody to tell).
* A permanent failure is reported to the API (`document.failed`) and dead-lettered at once.
* A transient failure (or any unexpected exception, treated the same way) is retried with a
  growing delay; the last allowed attempt is reported and dead-lettered.
* If the failure itself cannot be reported, the message is retried so the report is not lost,
  until the attempts run out.
"""

import json
import logging
import uuid
from dataclasses import dataclass
from enum import StrEnum
from typing import Protocol

from pydantic import ValidationError

from app.core.errors import IngestionError
from app.core.messages import DocumentDeleted, DocumentUploaded
from app.core.topology import ROUTING_DELETED, ROUTING_UPLOADED
from app.correlation import correlation_id_var

logger = logging.getLogger(__name__)


class Settlement(StrEnum):
    ACK = "ack"
    RETRY = "retry"
    DEAD_LETTER = "dead_letter"


@dataclass(frozen=True, slots=True)
class Outcome:
    settlement: Settlement
    delay_seconds: float = 0.0


class IngestionOperations(Protocol):
    async def handle_uploaded(self, message: DocumentUploaded) -> None: ...

    async def remove(self, message: DocumentDeleted) -> None: ...

    async def report_failure(
        self, document_id: uuid.UUID, error_code: str, correlation_id: str | None
    ) -> None: ...


class IngestionMessageHandler:
    def __init__(
        self,
        operations: IngestionOperations,
        *,
        max_attempts: int,
        retry_base_seconds: float,
        retry_cap_seconds: float,
    ) -> None:
        self._operations = operations
        self._max_attempts = max_attempts
        self._retry_base = retry_base_seconds
        self._retry_cap = retry_cap_seconds

    async def handle(
        self,
        routing_key: str,
        body: bytes,
        *,
        attempt: int,
        header_correlation_id: str | None,
    ) -> Outcome:
        if routing_key == ROUTING_UPLOADED:
            return await self._uploaded(body, attempt, header_correlation_id)
        if routing_key == ROUTING_DELETED:
            return await self._deleted(body, attempt, header_correlation_id)
        logger.error("message with an unknown routing key was dead-lettered")
        return Outcome(Settlement.DEAD_LETTER)

    async def _uploaded(
        self, body: bytes, attempt: int, header_correlation_id: str | None
    ) -> Outcome:
        message = _parse(DocumentUploaded, body)
        if message is None:
            return Outcome(Settlement.DEAD_LETTER)

        correlation_id = message.correlation_id or header_correlation_id
        token = correlation_id_var.set(correlation_id)
        try:
            try:
                await self._operations.handle_uploaded(message)
                return Outcome(Settlement.ACK)
            except Exception as exc:
                return await self._failed(message.document_id, exc, attempt, correlation_id)
        finally:
            correlation_id_var.reset(token)

    async def _deleted(
        self, body: bytes, attempt: int, header_correlation_id: str | None
    ) -> Outcome:
        message = _parse(DocumentDeleted, body)
        if message is None:
            return Outcome(Settlement.DEAD_LETTER)

        token = correlation_id_var.set(message.correlation_id or header_correlation_id)
        try:
            await self._operations.remove(message)
            return Outcome(Settlement.ACK)
        except Exception as exc:
            logger.warning("removing document %s failed: %s", message.document_id, _name(exc))
            if attempt >= self._max_attempts:
                return Outcome(Settlement.DEAD_LETTER)  # the document is gone: nobody to report to
            return Outcome(Settlement.RETRY, self._delay(attempt))
        finally:
            correlation_id_var.reset(token)

    async def _failed(
        self, document_id: uuid.UUID, error: Exception, attempt: int, correlation_id: str | None
    ) -> Outcome:
        code, permanent = _classify(error)
        final = permanent or attempt >= self._max_attempts
        logger.warning(
            "document %s attempt %d failed: %s (%s)", document_id, attempt, code, _name(error)
        )
        if not final:
            return Outcome(Settlement.RETRY, self._delay(attempt))

        try:
            await self._operations.report_failure(document_id, code, correlation_id)
        except Exception as exc:
            logger.warning(
                "document %s: the failure could not be reported: %s", document_id, _name(exc)
            )
            if attempt < self._max_attempts:
                return Outcome(Settlement.RETRY, self._delay(attempt))
        return Outcome(Settlement.DEAD_LETTER)

    def _delay(self, attempt: int) -> float:
        return min(self._retry_base * 2.0 ** max(attempt - 1, 0), self._retry_cap)


def _classify(error: Exception) -> tuple[str, bool]:
    if isinstance(error, IngestionError):
        return error.code, error.permanent
    return "Unexpected", False


def _name(error: Exception) -> str:
    return type(error).__name__


def _parse[T: (DocumentUploaded, DocumentDeleted)](model: type[T], body: bytes) -> T | None:
    try:
        return model.model_validate(json.loads(body))
    except (ValueError, ValidationError):
        # No detail in the log: validation errors echo the input, which may be hostile or personal.
        logger.error("a message that could not be read was dead-lettered")
        return None
