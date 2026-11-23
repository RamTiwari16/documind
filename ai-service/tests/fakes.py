"""Test doubles for the ingestion and chat tests (adapter fakes live in `app/adapters`)."""

import re
from collections.abc import Sequence
from typing import TYPE_CHECKING

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.vectorstore.base import ChunkPoint
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.core.chunking import PageText
from app.core.messages import DocumentFailed, DocumentIngested

if TYPE_CHECKING:
    from app.adapters.pii.base import PiiSpan


class RecordingPublisher:
    def __init__(self) -> None:
        self.ingested: list[tuple[DocumentIngested, str | None]] = []
        self.failed: list[tuple[DocumentFailed, str | None]] = []
        self.fail_with: Exception | None = None

    async def publish_ingested(self, event: DocumentIngested, correlation_id: str | None) -> None:
        if self.fail_with:
            raise self.fail_with
        self.ingested.append((event, correlation_id))

    async def publish_failed(self, event: DocumentFailed, correlation_id: str | None) -> None:
        if self.fail_with:
            raise self.fail_with
        self.failed.append((event, correlation_id))


class ScriptedExtractor:
    """Returns the given pages or raises the given exception; remembers what it was given."""

    def __init__(self, result: Sequence[PageText] | Exception) -> None:
        self.result = result
        self.calls: list[bytes] = []

    def extract(self, data: bytes) -> list[PageText]:
        self.calls.append(data)
        if isinstance(self.result, Exception):
            raise self.result
        return list(self.result)


class FailingEmbedder(FakeEmbedder):
    async def embed_passages(self, texts: Sequence[str]) -> list[list[float]]:
        raise RuntimeError("the model crashed with secret page text: " + texts[0])


class FailingStore(InMemoryVectorStore):
    def __init__(self, error: Exception) -> None:
        super().__init__()
        self.error = error

    async def upsert(self, points: Sequence[ChunkPoint]) -> None:
        raise self.error


class RegexPiiDetector:
    """A trivial `PiiDetector` for the chat tests, so they do not depend on Presidio (M5).

    Finds three things only: an e-mail address (`EMAIL`), twelve digits with optional single
    spaces (`AADHAAR`, no checksum) and a PAN shape, five capitals, four digits, one capital
    (`PAN`). Spans are sorted by position and never overlap. The import of `PiiSpan` is lazy so
    that the ingestion tests, which also import this module, do not need the PII port.
    """

    _PATTERNS = (
        ("EMAIL", re.compile(r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")),
        ("AADHAAR", re.compile(r"(?<!\d)(?:\d ?){11}\d(?!\d)")),
        ("PAN", re.compile(r"\b[A-Z]{5}[0-9]{4}[A-Z]\b")),
    )

    def __init__(self) -> None:
        self.calls = 0

    def find(self, text: str) -> "list[PiiSpan]":
        from app.adapters.pii.base import PiiSpan

        self.calls += 1
        found = [
            PiiSpan(entity, match.start(), match.end())  # type: ignore[arg-type]
            for entity, pattern in self._PATTERNS
            for match in pattern.finditer(text)
        ]
        found.sort(key=lambda span: (span.start, -span.end))
        spans: list[PiiSpan] = []
        for span in found:
            if not spans or span.start >= spans[-1].end:
                spans.append(span)
        return spans
