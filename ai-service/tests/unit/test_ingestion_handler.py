"""The failure policy of ADR-007: three attempts at most, permanent failures dead-letter at once."""

import json
import logging
import uuid

import pytest

from app.core.errors import PermanentIngestionError, TransientIngestionError
from app.core.messages import DocumentDeleted, DocumentUploaded
from app.core.topology import ROUTING_DELETED, ROUTING_UPLOADED
from app.correlation import correlation_id_var
from app.services.ingestion_handler import IngestionMessageHandler, Outcome, Settlement

DOCUMENT_ID = "5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11"


def _uploaded_body(**changes: object) -> bytes:
    body: dict[str, object] = {
        "documentId": DOCUMENT_ID,
        "folderId": "b7d5a2a8-77a6-4d65-8a40-2a6b0f4f2a10",
        "storagePath": "folder/doc.pdf",
        "contentHash": "a" * 64,
        "fileName": "Leave policy.pdf",
        "correlationId": "corr-from-body",
    }
    body.update(changes)
    return json.dumps(body).encode()


class FakeOperations:
    def __init__(self) -> None:
        self.uploaded: list[DocumentUploaded] = []
        self.deleted: list[DocumentDeleted] = []
        self.failures: list[tuple[uuid.UUID, str, str | None]] = []
        self.upload_error: Exception | None = None
        self.delete_error: Exception | None = None
        self.report_error: Exception | None = None
        self.seen_correlation: list[str | None] = []

    async def handle_uploaded(self, message: DocumentUploaded) -> None:
        self.seen_correlation.append(correlation_id_var.get())
        self.uploaded.append(message)
        if self.upload_error:
            raise self.upload_error

    async def remove(self, message: DocumentDeleted) -> None:
        self.deleted.append(message)
        if self.delete_error:
            raise self.delete_error

    async def report_failure(
        self, document_id: uuid.UUID, error_code: str, correlation_id: str | None
    ) -> None:
        if self.report_error:
            raise self.report_error
        self.failures.append((document_id, error_code, correlation_id))


@pytest.fixture
def operations() -> FakeOperations:
    return FakeOperations()


@pytest.fixture
def handler(operations: FakeOperations) -> IngestionMessageHandler:
    return IngestionMessageHandler(
        operations, max_attempts=3, retry_base_seconds=2, retry_cap_seconds=5
    )


async def _upload(
    handler: IngestionMessageHandler, attempt: int = 1, body: bytes | None = None
) -> Outcome:
    return await handler.handle(
        ROUTING_UPLOADED,
        body if body is not None else _uploaded_body(),
        attempt=attempt,
        header_correlation_id="corr-from-header",
    )


async def test_a_good_message_is_acknowledged(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    outcome = await _upload(handler)

    assert outcome == Outcome(Settlement.ACK)
    assert [m.document_id for m in operations.uploaded] == [uuid.UUID(DOCUMENT_ID)]
    assert operations.failures == []


async def test_the_correlation_id_of_the_message_is_in_force_while_it_is_handled(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    await _upload(handler)

    assert operations.seen_correlation == ["corr-from-body"]
    assert correlation_id_var.get() is None  # and it does not leak into the next message


async def test_the_header_correlation_id_is_used_when_the_body_has_none(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    await _upload(handler, body=_uploaded_body(correlationId=None))

    assert operations.seen_correlation == ["corr-from-header"]


@pytest.mark.parametrize("body", [b"not json", b"{}", b'{"documentId": "nope"}', b"[1, 2]", b""])
async def test_a_message_that_cannot_be_read_goes_to_the_dead_letter_queue(
    handler: IngestionMessageHandler, operations: FakeOperations, body: bytes
) -> None:
    outcome = await _upload(handler, body=body)

    assert outcome == Outcome(Settlement.DEAD_LETTER)
    assert operations.uploaded == []
    assert operations.failures == []


async def test_a_message_with_an_unknown_routing_key_goes_to_the_dead_letter_queue(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    outcome = await handler.handle(
        "document.something_else", b"{}", attempt=1, header_correlation_id=None
    )

    assert outcome == Outcome(Settlement.DEAD_LETTER)


async def test_a_permanent_failure_is_reported_and_dead_lettered_at_once(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    operations.upload_error = PermanentIngestionError("Pdf.Encrypted")

    outcome = await _upload(handler, attempt=1)

    assert outcome == Outcome(Settlement.DEAD_LETTER)
    assert operations.failures == [(uuid.UUID(DOCUMENT_ID), "Pdf.Encrypted", "corr-from-body")]


@pytest.mark.parametrize(("attempt", "delay"), [(1, 2.0), (2, 4.0)])
async def test_a_transient_failure_is_retried_with_a_growing_delay(
    handler: IngestionMessageHandler, operations: FakeOperations, attempt: int, delay: float
) -> None:
    operations.upload_error = TransientIngestionError("VectorStore.Unavailable")

    outcome = await _upload(handler, attempt=attempt)

    assert outcome == Outcome(Settlement.RETRY, delay_seconds=delay)
    assert operations.failures == []  # not final yet: nothing is reported


async def test_the_third_failed_attempt_is_reported_and_dead_lettered(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    operations.upload_error = TransientIngestionError("VectorStore.Unavailable")

    outcome = await _upload(handler, attempt=3)

    assert outcome == Outcome(Settlement.DEAD_LETTER)
    assert operations.failures == [
        (uuid.UUID(DOCUMENT_ID), "VectorStore.Unavailable", "corr-from-body")
    ]


async def test_the_retry_delay_is_capped(operations: FakeOperations) -> None:
    handler = IngestionMessageHandler(
        operations, max_attempts=10, retry_base_seconds=2, retry_cap_seconds=5
    )
    operations.upload_error = TransientIngestionError("Embedding.Failed")

    outcome = await _upload(handler, attempt=6)

    assert outcome == Outcome(Settlement.RETRY, delay_seconds=5.0)


async def test_an_unexpected_exception_is_treated_as_transient_and_its_text_stays_private(
    handler: IngestionMessageHandler,
    operations: FakeOperations,
    caplog: pytest.LogCaptureFixture,
) -> None:
    caplog.set_level(logging.DEBUG)
    operations.upload_error = RuntimeError("secret page text xylophone")

    first = await _upload(handler, attempt=1)
    last = await _upload(handler, attempt=3)

    assert first.settlement is Settlement.RETRY
    assert last.settlement is Settlement.DEAD_LETTER
    assert operations.failures[-1][1] == "Unexpected"
    assert "xylophone" not in "\n".join(r.getMessage() + str(r.exc_info) for r in caplog.records)


async def test_when_the_failure_cannot_be_reported_the_message_is_tried_again(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    operations.upload_error = PermanentIngestionError("Pdf.Encrypted")
    operations.report_error = ConnectionError("broker down")

    early = await _upload(handler, attempt=1)
    final = await _upload(handler, attempt=3)

    assert early.settlement is Settlement.RETRY
    assert final.settlement is Settlement.DEAD_LETTER  # no attempts left: it must not loop forever


async def test_a_delete_message_is_acknowledged(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    body = json.dumps({"documentId": DOCUMENT_ID}).encode()

    outcome = await handler.handle(ROUTING_DELETED, body, attempt=1, header_correlation_id=None)

    assert outcome == Outcome(Settlement.ACK)
    assert [m.document_id for m in operations.deleted] == [uuid.UUID(DOCUMENT_ID)]


async def test_a_failing_delete_is_retried_then_dead_lettered_without_a_failure_event(
    handler: IngestionMessageHandler, operations: FakeOperations
) -> None:
    operations.delete_error = TransientIngestionError("VectorStore.Unavailable")
    body = json.dumps({"documentId": DOCUMENT_ID}).encode()

    first = await handler.handle(ROUTING_DELETED, body, attempt=1, header_correlation_id=None)
    last = await handler.handle(ROUTING_DELETED, body, attempt=3, header_correlation_id=None)

    assert first.settlement is Settlement.RETRY
    assert last.settlement is Settlement.DEAD_LETTER
    assert operations.failures == []  # the document no longer exists on the API side
