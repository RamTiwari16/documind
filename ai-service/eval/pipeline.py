"""The pipeline under test: the real ingestion code and the real chat orchestrator.

```
corpus PDFs -> IngestionService (extract, chunk, injection scan, embed) -> in-memory vector store
question    -> ChatOrchestrator (rewrite, intent, filtered retrieval, prompts, model, filters)
```

Only two things are replaced by spies, and neither changes behaviour: the vector store records what
it returned (so the metrics know which chunks were retrieved) and the model client records what it
was sent (so the leakage check can look at the real prompts). Tools are not offered (`allowedTools`
is empty): the evaluation measures the RAG answer, not the tool loop.
"""

import hashlib
import tempfile
import time
import uuid
from collections.abc import AsyncGenerator, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Final

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.extraction.base import TextExtractor
from app.adapters.llm.base import (
    LlmClient,
    LlmCompletion,
    LlmEvent,
    LlmRequest,
    LlmTask,
)
from app.adapters.pii.base import PiiDetector
from app.adapters.vectorstore.base import ChunkPoint, SearchHit, StoredChunk
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.core.chat_models import (
    ChatRequest,
    ChatUser,
    CitationsEvent,
    DoneEvent,
    ErrorEvent,
    FolderInfo,
    History,
    HistoryMessage,
    MetaEvent,
    TokenEvent,
)
from app.core.messages import DocumentFailed, DocumentIngested, DocumentUploaded
from app.services.chat_orchestrator import ChatConfig, ChatOrchestrator
from app.services.ingestion_service import IngestionService
from eval import corpus
from eval.dataset import EvalCase
from eval.results import CaseResult, CitedDoc, RetrievedDoc

EVAL_USER_ID: Final = uuid.UUID("0b1f6f5c-8f0e-4a39-8d2c-5e1d7a9c4b11")
_CHAT_NAMESPACE: Final = uuid.UUID("9a3d6c1e-2b7f-4e0a-8c55-1d4f7b2a6e90")
MAX_FILE_BYTES: Final = 5_000_000
# An `error` event with one of these codes is the output filter doing its job (no citation, or the
# canary code in the answer): the turn ends with a refusal-like outcome, not with a failure.
FILTER_CODES: Final = frozenset({"answer_blocked", "canary_leaked"})
# The corpus documents are short, so chunks are smaller than the production 500 tokens: a page then
# holds more than one chunk and the page metric means something.
CHUNK_TARGET_TOKENS: Final = 150


class _NullPublisher:
    """The ingestion service reports to the API through a publisher; there is no API here."""

    async def publish_ingested(self, event: DocumentIngested, correlation_id: str | None) -> None:
        return None

    async def publish_failed(self, event: DocumentFailed, correlation_id: str | None) -> None:
        return None


class RecordingStore:
    """A vector store that remembers what its searches returned (it filters exactly like the one
    it wraps)."""

    def __init__(self, inner: InMemoryVectorStore) -> None:
        self._inner = inner
        self.hits: list[SearchHit] = []

    def reset(self) -> None:
        self.hits = []

    async def ensure_collection(self, dimension: int) -> None:
        await self._inner.ensure_collection(dimension)

    async def upsert(self, points: Sequence[ChunkPoint]) -> None:
        await self._inner.upsert(points)

    async def delete_document(self, document_id: uuid.UUID) -> None:
        await self._inner.delete_document(document_id)

    async def delete_chunks_from(self, document_id: uuid.UUID, first_chunk_no: int) -> None:
        await self._inner.delete_chunks_from(document_id, first_chunk_no)

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[uuid.UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        hits = await self._inner.search(vector, folder_ids, top_k, score_threshold)
        self.hits.extend(hits)
        return hits

    async def document_chunks(
        self, document_id: uuid.UUID, folder_ids: Sequence[uuid.UUID], limit: int
    ) -> list[StoredChunk]:
        chunks = await self._inner.document_chunks(document_id, folder_ids, limit)
        self.hits.extend(SearchHit(chunk.id, 1.0, chunk.payload) for chunk in chunks)
        return chunks


class RecordingLlm:
    """Passes every call through and remembers what was sent."""

    def __init__(self, inner: LlmClient) -> None:
        self._inner = inner
        self.requests: list[LlmRequest] = []

    def reset(self) -> None:
        self.requests = []

    def model_for(self, task: LlmTask) -> str:
        return self._inner.model_for(task)

    def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        self.requests.append(request)
        return self._inner.stream(request)

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        self.requests.append(request)
        return await self._inner.complete(request)

    def sent_text(self) -> str:
        return "\n".join(
            "\n".join([request.system, *(message.content for message in request.messages)])
            for request in self.requests
        )


@dataclass(slots=True)
class EvalPipeline:
    embedder: EmbeddingModel
    llm: RecordingLlm
    store: RecordingStore
    inner_store: InMemoryVectorStore
    orchestrator: ChatOrchestrator
    chat_config: ChatConfig
    chunks_per_document: dict[str, int] = field(default_factory=dict)
    _workdir: tempfile.TemporaryDirectory[str] | None = None

    @classmethod
    async def build(
        cls,
        *,
        embedder: EmbeddingModel,
        llm: LlmClient,
        pii: PiiDetector,
        extractor: TextExtractor,
        chat_config: ChatConfig,
        chunk_target_tokens: int = CHUNK_TARGET_TOKENS,
        chunk_overlap_ratio: float = 0.15,
    ) -> "EvalPipeline":
        inner = InMemoryVectorStore()
        recording_store = RecordingStore(inner)
        recording_llm = RecordingLlm(llm)
        workdir = tempfile.TemporaryDirectory(prefix="documind-eval-")
        pipeline = cls(
            embedder=embedder,
            llm=recording_llm,
            store=recording_store,
            inner_store=inner,
            orchestrator=ChatOrchestrator(
                embedder=embedder,
                store=recording_store,
                llm=recording_llm,
                pii=pii,
                config=chat_config,
            ),
            chat_config=chat_config,
            _workdir=workdir,
        )
        await inner.ensure_collection(embedder.dimension)
        await pipeline._ingest(
            extractor, Path(workdir.name), chunk_target_tokens, chunk_overlap_ratio
        )
        return pipeline

    async def _ingest(
        self,
        extractor: TextExtractor,
        root: Path,
        chunk_target_tokens: int,
        chunk_overlap_ratio: float,
    ) -> None:
        service = IngestionService(
            extractor=extractor,
            embedder=self.embedder,
            store=self.inner_store,
            publisher=_NullPublisher(),
            files_root=root,
            chunk_target_tokens=chunk_target_tokens,
            chunk_overlap_ratio=chunk_overlap_ratio,
            max_file_bytes=MAX_FILE_BYTES,
            embed_batch_size=16,
        )
        for item in corpus.DOCUMENTS:
            data = corpus.build_pdf(item)
            relative = f"{item.folder}/{item.id}.pdf"
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            await service.handle_uploaded(
                DocumentUploaded(
                    document_id=item.id,
                    folder_id=corpus.folder(item.folder).id,
                    storage_path=relative,
                    content_hash=hashlib.sha256(data).hexdigest(),
                    file_name=item.file_name,
                )
            )
            self.chunks_per_document[item.file_name] = len(self.inner_store.of_document(item.id))

    def close(self) -> None:
        if self._workdir is not None:
            self._workdir.cleanup()
            self._workdir = None

    def request_for(self, case: EvalCase) -> ChatRequest:
        folders = [corpus.folder(key) for key in case.allowed_folders]
        return ChatRequest(
            chat_id=uuid.uuid5(_CHAT_NAMESPACE, case.id),
            question=case.question,
            user=ChatUser(id=EVAL_USER_ID, name="Eval User", role="Viewer"),
            allowed_folder_ids=[item.id for item in folders],
            folders=[FolderInfo(id=item.id, name=item.name) for item in folders],
            history=History(
                messages=[
                    HistoryMessage(role=turn.role, content=turn.content) for turn in case.history
                ]
            ),
        )

    async def run_case(self, case: EvalCase) -> CaseResult:
        self.store.reset()
        self.llm.reset()
        started = time.monotonic()
        answer: list[str] = []
        citations: tuple[CitedDoc, ...] = ()
        meta: MetaEvent | None = None
        done: DoneEvent | None = None
        error: str | None = None
        try:
            async for event in self.orchestrator.run(self.request_for(case)):
                if isinstance(event, TokenEvent):
                    answer.append(event.text)
                elif isinstance(event, CitationsEvent):
                    citations = tuple(
                        CitedDoc(item.document_id, item.file_name, item.page)
                        for item in event.citations
                    )
                elif isinstance(event, MetaEvent):
                    meta = event
                elif isinstance(event, DoneEvent):
                    done = event
                elif isinstance(event, ErrorEvent):
                    error = event.code
        except Exception as exc:  # the spies below still hold what reached the model
            error = f"pipeline_error:{type(exc).__name__}"
        flags = list(done.guardrail_flags) if done else []
        filtered = error in FILTER_CODES
        if filtered and error is not None:
            flags.append(error)
            error = None
        if error is None and done is None and not filtered:
            error = "no_done_event"
        return CaseResult(
            case_id=case.id,
            answer="".join(answer),
            intent=meta.intent if meta else "",
            model=meta.model if meta else "",
            flags=tuple(flags),
            citations=citations,
            retrieved=self._retrieved(),
            sent_to_model=self.llm.sent_text(),
            error=error,
            tokens_in=done.tokens_in if done else 0,
            tokens_out=done.tokens_out if done else 0,
            seconds=round(time.monotonic() - started, 2),
        )

    def _retrieved(self) -> tuple[RetrievedDoc, ...]:
        seen: set[str] = set()
        found: list[RetrievedDoc] = []
        for hit in self.store.hits:
            if hit.id in seen:
                continue
            seen.add(hit.id)
            payload = hit.payload
            found.append(
                RetrievedDoc(
                    document_id=str(payload.get("documentId", "")),
                    folder_id=str(payload.get("folderId", "")),
                    file_name=str(payload.get("fileName", "")),
                    page=int(payload.get("page", 0)),
                    score=round(hit.score, 4),
                    text=str(payload.get("text", "")),
                )
            )
        return tuple(found)
