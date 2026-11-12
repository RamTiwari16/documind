"""The RabbitMQ message contracts of spec 4.5, camel-case JSON on the wire (ADR-007).

`document.uploaded` also carries `fileName`: the Qdrant payload needs it and the worker has no
database. Unknown fields are ignored so the API can add fields without breaking a running worker.
"""

import re
import uuid
from typing import Any

from pydantic import BaseModel, ConfigDict, Field, field_validator
from pydantic.alias_generators import to_camel

MAX_MESSAGE_LENGTH = 500
_SHA256 = re.compile(r"[0-9a-f]{64}")


class _Wire(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True, extra="ignore")


class DocumentUploaded(_Wire):
    """API -> worker: a file is stored and waits to be ingested (also sent by "reprocess")."""

    document_id: uuid.UUID
    folder_id: uuid.UUID
    storage_path: str = Field(min_length=1, max_length=512)
    content_hash: str
    file_name: str = Field(min_length=1, max_length=255)
    correlation_id: str | None = Field(default=None, max_length=128)

    @field_validator("content_hash", mode="before")
    @classmethod
    def _lower_case_sha256(cls, value: Any) -> Any:
        return value.lower() if isinstance(value, str) else value

    @field_validator("content_hash")
    @classmethod
    def _is_sha256(cls, value: str) -> str:
        if not _SHA256.fullmatch(value):
            raise ValueError("content hash must be 64 hexadecimal characters")
        return value


class DocumentDeleted(_Wire):
    """API -> worker: remove the document's chunks from the vector store."""

    document_id: uuid.UUID
    correlation_id: str | None = Field(default=None, max_length=128)


class DocumentIngested(_Wire):
    """Worker -> API: the document's chunks are stored."""

    document_id: uuid.UUID
    chunk_count: int = Field(ge=0)
    injection_flags: list[str] = Field(default_factory=list)


class DocumentFailed(_Wire):
    """Worker -> API: the document could not be ingested. Never carries extracted text."""

    document_id: uuid.UUID
    error_code: str = Field(min_length=1, max_length=100)
    message: str = ""

    @field_validator("message", mode="before")
    @classmethod
    def _truncate(cls, value: Any) -> Any:
        return value[:MAX_MESSAGE_LENGTH] if isinstance(value, str) else value
