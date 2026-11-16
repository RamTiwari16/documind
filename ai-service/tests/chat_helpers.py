"""Builders for the chat tests: requests, a seeded store, an embedder with controlled scores."""

import math
import uuid
from collections.abc import AsyncGenerator, Sequence
from typing import Any

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.llm.fake import FakeLlmClient, FakeTurn
from app.adapters.vectorstore.base import ChunkPoint, SearchHit, VectorStore
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.core.chat_models import ChatEvent, ChatRequest, CitationsEvent, ErrorEvent, TokenEvent
from app.core.ids import point_id
from app.services.chat_orchestrator import ChatConfig, ChatOrchestrator

HR_FOLDER = uuid.UUID("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
FINANCE_FOLDER = uuid.UUID("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")
LEGAL_FOLDER = uuid.UUID("cccccccc-cccc-4ccc-8ccc-cccccccccccc")
USER_ID = uuid.UUID("11111111-1111-4111-8111-111111111111")

# Words the test embedder knows. A text's vector counts them, so two texts about the same things
# have a high cosine similarity and unrelated texts have none (a controlled stand-in for e5).
VOCABULARY = (
    "leave", "policy", "salary", "budget", "audit", "contract", "travel", "holiday", "page",
    "folder", "days", "refund", "security", "password", "board",
)  # fmt: skip
OTHER = len(VOCABULARY)


class KeywordEmbedder(FakeEmbedder):
    """Same words, same direction. Text with no known word gets its own axis (similarity 0)."""

    def __init__(self) -> None:
        super().__init__(dimension=len(VOCABULARY) + 1, model_name="keyword-embedder")

    def _vector(self, text: str) -> list[float]:
        words = [word.strip(".,?![]()\"'").lower() for word in text.split()]
        counts = [float(words.count(term)) for term in VOCABULARY]
        counts.append(0.0 if any(counts) else 1.0)
        norm = math.sqrt(sum(value * value for value in counts))
        return [value / norm for value in counts]


def chunk_point(
    *,
    folder: uuid.UUID,
    text: str,
    file_name: str = "policy.pdf",
    page: int = 1,
    chunk_no: int = 0,
    document: uuid.UUID | None = None,
    injection: bool = False,
    embedder: FakeEmbedder | None = None,
) -> ChunkPoint:
    document = document or uuid.uuid5(uuid.NAMESPACE_URL, f"{folder}/{file_name}")
    vector = (embedder or KeywordEmbedder())._vector(text)
    return ChunkPoint(
        id=point_id(document, chunk_no),
        vector=vector,
        payload={
            "documentId": str(document),
            "folderId": str(folder),
            "fileName": file_name,
            "page": page,
            "chunkNo": chunk_no,
            "text": text,
            "embeddingModel": "keyword-embedder",
            "injectionSuspected": injection,
        },
    )


async def seeded_store(*points: ChunkPoint) -> InMemoryVectorStore:
    store = InMemoryVectorStore()
    await store.ensure_collection(len(VOCABULARY) + 1)
    await store.upsert(points)
    return store


def make_request(
    question: str = "What is the leave policy?",
    *,
    folders: Sequence[uuid.UUID] = (HR_FOLDER,),
    history: Sequence[tuple[str, str]] = (),
    language: str = "en",
    memories: Sequence[str] = (),
    name: str = "Asha Rao",
    department: str = "HR",
    role: str = "Viewer",
) -> ChatRequest:
    body: dict[str, Any] = {
        "chatId": str(uuid.uuid4()),
        "correlationId": "test-correlation",
        "question": question,
        "user": {
            "id": str(USER_ID),
            "name": name,
            "role": role,
            "department": department,
            "language": language,
        },
        "allowedFolderIds": [str(folder) for folder in folders],
        "allowedTools": [],
        "memories": [{"id": str(uuid.uuid4()), "text": text} for text in memories],
        "history": {
            "summary": None,
            "messages": [{"role": role_, "content": content} for role_, content in history],
        },
        "contextToken": None,
    }
    return ChatRequest.model_validate(body)


async def collect_events(orchestrator: ChatOrchestrator, request: ChatRequest) -> list[ChatEvent]:
    return [event async for event in orchestrator.run(request)]


def names(events: Sequence[ChatEvent]) -> list[str]:
    return [event.name for event in events]


def streamed_text(events: Sequence[ChatEvent]) -> str:
    return "".join(event.text for event in events if isinstance(event, TokenEvent))


def error_of(events: Sequence[ChatEvent]) -> ErrorEvent:
    [error] = [event for event in events if isinstance(event, ErrorEvent)]
    return error


def citations_of(events: Sequence[ChatEvent]) -> CitationsEvent:
    [citations] = [event for event in events if isinstance(event, CitationsEvent)]
    return citations


class SpyStore(InMemoryVectorStore):
    """Records every search: which folders were asked for."""

    def __init__(self) -> None:
        super().__init__()
        self.searches: list[list[uuid.UUID]] = []

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[uuid.UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        self.searches.append(list(folder_ids))
        return await super().search(vector, folder_ids, top_k, score_threshold)


class LeakyStore(InMemoryVectorStore):
    """A faulty store that ignores the folder filter (to prove the core does not trust it)."""

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[uuid.UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        everything = await super().search(
            vector, [HR_FOLDER, FINANCE_FOLDER, LEGAL_FOLDER], 50, None
        )
        return everything


def orchestrator_for(
    store: VectorStore,
    llm: FakeLlmClient,
    *,
    embedder: FakeEmbedder | None = None,
    config: ChatConfig | None = None,
    canary: str = "qx-0123456789abcdef",
) -> ChatOrchestrator:
    return ChatOrchestrator(
        embedder=embedder or KeywordEmbedder(),
        store=store,
        llm=llm,
        config=config or ChatConfig(score_threshold=0.5),
        canary_factory=lambda: canary,
    )


def answering(*chunks: str, tokens_in: int | None = 120, tokens_out: int | None = 15) -> FakeTurn:
    return FakeTurn(chunks=tuple(chunks), tokens_in=tokens_in, tokens_out=tokens_out)


async def stream_of(events: AsyncGenerator[ChatEvent, None]) -> list[ChatEvent]:
    return [event async for event in events]
