"""Test doubles for the ingestion tests (the adapters' own fakes live in `app/adapters`)."""

from collections.abc import Sequence

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.vectorstore.base import ChunkPoint
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.core.chunking import PageText
from app.core.messages import DocumentFailed, DocumentIngested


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
