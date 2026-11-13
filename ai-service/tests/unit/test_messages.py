"""The RabbitMQ contracts of spec 4.5 (plus `fileName`, ADR-007). Camel-case JSON on the wire."""

import json
import uuid

import pytest
from pydantic import ValidationError

from app.core.messages import (
    DocumentDeleted,
    DocumentFailed,
    DocumentIngested,
    DocumentUploaded,
)

DOCUMENT_ID = "5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11"
FOLDER_ID = "b7d5a2a8-77a6-4d65-8a40-2a6b0f4f2a10"
HASH = "a" * 64


def _uploaded(**changes: object) -> dict[str, object]:
    body: dict[str, object] = {
        "documentId": DOCUMENT_ID,
        "folderId": FOLDER_ID,
        "storagePath": "b7d5a2a877a64d658a402a6b0f4f2a10/0123456789abcdef.pdf",
        "contentHash": HASH,
        "fileName": "Leave policy.pdf",
        "correlationId": "corr-1",
    }
    body.update(changes)
    return body


def test_an_uploaded_event_is_read_from_camel_case_json() -> None:
    message = DocumentUploaded.model_validate_json(json.dumps(_uploaded()))

    assert message.document_id == uuid.UUID(DOCUMENT_ID)
    assert message.folder_id == uuid.UUID(FOLDER_ID)
    assert message.storage_path.endswith(".pdf")
    assert message.content_hash == HASH
    assert message.file_name == "Leave policy.pdf"
    assert message.correlation_id == "corr-1"


def test_unknown_fields_are_ignored_so_the_api_can_add_some() -> None:
    message = DocumentUploaded.model_validate(_uploaded(somethingNew=1))

    assert message.document_id == uuid.UUID(DOCUMENT_ID)


@pytest.mark.parametrize(
    "changes",
    [
        {"documentId": "not-a-guid"},
        {"folderId": None},
        {"storagePath": ""},
        {"storagePath": "x" * 600},
        {"contentHash": "abc"},
        {"contentHash": "g" * 64},
        {"fileName": ""},
        {"fileName": "n" * 300},
    ],
)
def test_an_invalid_uploaded_event_is_rejected(changes: dict[str, object]) -> None:
    with pytest.raises(ValidationError):
        DocumentUploaded.model_validate(_uploaded(**changes))


def test_the_content_hash_is_compared_case_insensitively() -> None:
    message = DocumentUploaded.model_validate(_uploaded(contentHash="A" * 64))

    assert message.content_hash == "a" * 64


def test_a_deleted_event_needs_only_the_document_id() -> None:
    message = DocumentDeleted.model_validate({"documentId": DOCUMENT_ID})

    assert message.document_id == uuid.UUID(DOCUMENT_ID)


def test_an_ingested_event_serialises_to_camel_case() -> None:
    event = DocumentIngested(
        document_id=uuid.UUID(DOCUMENT_ID), chunk_count=12, injection_flags=["instruction_override"]
    )

    assert json.loads(event.model_dump_json(by_alias=True)) == {
        "documentId": DOCUMENT_ID,
        "chunkCount": 12,
        "injectionFlags": ["instruction_override"],
    }


def test_a_failed_event_serialises_to_camel_case_and_truncates_the_message() -> None:
    event = DocumentFailed(
        document_id=uuid.UUID(DOCUMENT_ID), error_code="Pdf.Encrypted", message="m" * 5000
    )

    body = json.loads(event.model_dump_json(by_alias=True))

    assert body["documentId"] == DOCUMENT_ID
    assert body["errorCode"] == "Pdf.Encrypted"
    assert len(body["message"]) <= 500
