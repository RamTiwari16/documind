"""Builders for the chat tests: requests, a seeded store, an embedder with controlled scores."""

import json
import math
import uuid
from collections.abc import AsyncGenerator, Callable, Mapping, Sequence
from typing import Any

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.llm.base import LlmClient, LlmCompletion, LlmEvent, LlmRequest, TextDelta, Usage
from app.adapters.llm.fake import FakeTurn
from app.adapters.tools.base import ToolExecutor
from app.adapters.vectorstore.base import ChunkPoint, SearchHit, StoredChunk, VectorStore
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.core.chat_models import ChatEvent, ChatRequest, CitationsEvent, ErrorEvent, TokenEvent
from app.core.ids import point_id
from app.services.chat_orchestrator import ChatConfig, ChatOrchestrator
from tests.fakes import RegexPiiDetector

HR_FOLDER = uuid.UUID("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
FINANCE_FOLDER = uuid.UUID("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")
LEGAL_FOLDER = uuid.UUID("cccccccc-cccc-4ccc-8ccc-cccccccccccc")
USER_ID = uuid.UUID("11111111-1111-4111-8111-111111111111")

LEAVE_TEXT = "Leave policy: every employee gets 20 days of leave per year."
SECRET_TEXT = "Budget audit salary refund SECRET-FINANCE-FIGURES for the board."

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
    summary: str | None = None,
    folder_names: Sequence[tuple[uuid.UUID, str]] | None = None,
    extra: Mapping[str, Any] | None = None,
    user_extra: Mapping[str, Any] | None = None,
) -> ChatRequest:
    """A request in the wire shape. `folder_names` (M5) adds the `folders` list: left as None the
    key is absent, as it is for a caller that predates it. `extra` and `user_extra` add fields the
    contract does not know (an e-mail, a token) to prove that they go nowhere."""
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
            **(user_extra or {}),
        },
        "allowedFolderIds": [str(folder) for folder in folders],
        "allowedTools": [],
        "memories": [{"id": str(uuid.uuid4()), "text": text} for text in memories],
        "history": {
            "summary": summary,
            "messages": [{"role": role_, "content": content} for role_, content in history],
        },
        "contextToken": None,
    }
    if folder_names is not None:
        body["folders"] = [{"id": str(folder), "name": text} for folder, text in folder_names]
    body.update(extra or {})
    return ChatRequest.model_validate(body)


def conversation_of(count: int) -> list[tuple[str, str]]:
    """`count` alternating messages, the user first: `user message 0`, `assistant message 1`, ..."""
    return [
        ("user", f"user message {n}") if n % 2 == 0 else ("assistant", f"assistant message {n}")
        for n in range(count)
    ]


async def collect_events(orchestrator: ChatOrchestrator, request: ChatRequest) -> list[ChatEvent]:
    return [event async for event in orchestrator.run(request)]


def names(events: Sequence[ChatEvent]) -> list[str]:
    return [event.name for event in events]


def shape(events: Sequence[ChatEvent]) -> list[str]:
    """The event names with a run of `token` events written once: the order that matters
    (meta, token(s), [citations], [memory], [summary], done) without caring how text is cut."""
    result: list[str] = []
    for name in names(events):
        if name == "token" and result and result[-1] == "token":
            continue
        result.append(name)
    return result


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
        self.document_reads: list[tuple[uuid.UUID, list[uuid.UUID], int]] = []

    async def document_chunks(
        self, document_id: uuid.UUID, folder_ids: Sequence[uuid.UUID], limit: int
    ) -> list[StoredChunk]:
        self.document_reads.append((document_id, list(folder_ids), limit))
        return await super().document_chunks(document_id, folder_ids, limit)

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


async def hr_and_finance_store() -> SpyStore:
    """HR holds the leave policy (page 3), Finance the secret budget text (page 7)."""
    store = SpyStore()
    await store.upsert(
        [
            chunk_point(folder=HR_FOLDER, text=LEAVE_TEXT, file_name="leave.pdf", page=3),
            chunk_point(folder=FINANCE_FOLDER, text=SECRET_TEXT, file_name="budget.pdf", page=7),
        ]
    )
    return store


# ---- the M5 model calls: the intent classifier, the rewrite and the history summary ------------


def intent_json(
    intent: str = "document_question",
    *,
    confidence: float = 0.9,
    memory: str = "",
    folder: str = "",
) -> str:
    """What the classifier model returns (optional fields are empty strings, never null)."""
    return json.dumps(
        {"intent": intent, "confidence": confidence, "memory": memory, "folder": folder}
    )


def intent_reply(
    intent: str = "document_question",
    *,
    confidence: float = 0.9,
    memory: str = "",
    folder: str = "",
    tokens_in: int | None = None,
    tokens_out: int | None = None,
) -> FakeTurn:
    return FakeTurn(
        chunks=(intent_json(intent, confidence=confidence, memory=memory, folder=folder),),
        tokens_in=tokens_in,
        tokens_out=tokens_out,
    )


def rewrite_reply(
    question: str, *, tokens_in: int | None = None, tokens_out: int | None = None
) -> FakeTurn:
    """The rewrite model's answer in the `rewrite.v2` shape: `{"question": ...}`."""
    return FakeTurn(
        chunks=(json.dumps({"question": question}),), tokens_in=tokens_in, tokens_out=tokens_out
    )


def summary_reply(
    summary: str, *, tokens_in: int | None = None, tokens_out: int | None = None
) -> FakeTurn:
    """The history-summary model's answer: `{"summary": ...}`."""
    return FakeTurn(
        chunks=(json.dumps({"summary": summary}),), tokens_in=tokens_in, tokens_out=tokens_out
    )


def by_task(**turns: FakeTurn | str) -> Callable[[LlmRequest], FakeTurn | str]:
    """A `FakeLlmClient` responder that answers by task, whatever the order of the calls:
    `by_task(intent=..., rewrite=..., answer=...)`. A task nobody scripted fails the test."""

    def respond(request: LlmRequest) -> FakeTurn | str:
        if request.task not in turns:
            raise AssertionError(f"unexpected {request.task} call to the model")
        return turns[request.task]

    return respond


class IntentDefaultingLlm:
    """Wraps an LLM so the M3-era chat tests keep their scripts.

    Every `intent` request is answered here with `document_question` (confidence 1) and never
    reaches the wrapped client, so a test written before M5 still sees only the rewrite and the
    answer calls. Every other request passes straight through. Tests of the M5 behaviour do not
    use it: they pass `intent_scripted=True` to `orchestrator_for` and script the classifier."""

    def __init__(self, inner: LlmClient) -> None:
        self.inner = inner

    def model_for(self, task: Any) -> str:
        return self.inner.model_for(task)

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        if request.task == "intent":
            yield TextDelta(intent_json(confidence=1.0))
            yield Usage()
            return
        events = self.inner.stream(request)
        try:
            async for event in events:
                yield event
        finally:
            await events.aclose()

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        if request.task == "intent":
            return LlmCompletion(intent_json(confidence=1.0), self.inner.model_for("intent"))
        return await self.inner.complete(request)


def orchestrator_for(
    store: VectorStore,
    llm: Any,
    *,
    embedder: FakeEmbedder | None = None,
    config: ChatConfig | None = None,
    canary: str = "qx-0123456789abcdef",
    pii: Any = None,
    intent_scripted: bool = False,
    tools: ToolExecutor | None = None,
) -> ChatOrchestrator:
    """An orchestrator over fakes. `pii` defaults to the regex test double (no Presidio).
    Unless `intent_scripted`, the classifier calls are answered with `document_question`."""
    return ChatOrchestrator(
        embedder=embedder or KeywordEmbedder(),
        store=store,
        llm=llm if intent_scripted else IntentDefaultingLlm(llm),
        pii=pii or RegexPiiDetector(),
        config=config or ChatConfig(score_threshold=0.5),
        canary_factory=lambda: canary,
        tools=tools,
    )


def answering(*chunks: str, tokens_in: int | None = 120, tokens_out: int | None = 15) -> FakeTurn:
    return FakeTurn(chunks=tuple(chunks), tokens_in=tokens_in, tokens_out=tokens_out)


async def stream_of(events: AsyncGenerator[ChatEvent, None]) -> list[ChatEvent]:
    return [event async for event in events]
