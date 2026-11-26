"""Retrieval: a question in, the best readable chunks out (spec component 2 and 3).

The permission filter lives here *and* in both stores. Three rules, each with a test:

* An empty `allowed_folder_ids` returns nothing, and neither the embedder nor the store is
  called: "no folders" can never turn into "every folder".
* The store is asked for chunks inside the allowed folders only, but its answer is not trusted:
  a hit from another folder, or one below the threshold, is dropped here and counted, so a faulty
  store (or a future adapter) cannot widen access by itself.
* Nothing in a question or in a chunk can change the folder list: it comes from the caller only.
"""

import logging
from collections.abc import Sequence
from dataclasses import dataclass
from typing import Any
from uuid import UUID

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.vectorstore.base import SearchHit, StoredChunk, VectorStore

logger = logging.getLogger(__name__)


@dataclass(frozen=True, slots=True)
class RetrievedChunk:
    n: int  # 1-based rank, the number the model cites with [n]
    chunk_id: str
    document_id: str
    folder_id: str
    file_name: str
    page: int
    chunk_no: int
    text: str
    score: float
    injection_suspected: bool


@dataclass(frozen=True, slots=True)
class RetrievalResult:
    chunks: list[RetrievedChunk]
    rejected_hits: int = 0  # hits from outside the folders or below the threshold (store fault)
    malformed_hits: int = 0  # hits without the payload a chunk needs, or repeated
    vector: list[float] | None = None  # the embedded query, to search again without embedding again


async def retrieve(
    *,
    embedder: EmbeddingModel,
    store: VectorStore,
    query: str,
    allowed_folder_ids: Sequence[UUID],
    top_k: int,
    score_threshold: float,
    vector: Sequence[float] | None = None,
) -> RetrievalResult:
    folders = sorted(set(allowed_folder_ids), key=str)
    allowed = {str(folder_id) for folder_id in folders}
    if not allowed or top_k < 1 or not query.strip():
        return RetrievalResult([])

    if vector is None:
        [embedded] = await embedder.embed_queries([query])
        vector = embedded
    hits = await store.search(vector, folders, top_k, score_threshold)

    accepted: list[SearchHit] = []
    rejected = 0
    for hit in hits:
        if hit.payload.get("folderId") in allowed and hit.score >= score_threshold:
            accepted.append(hit)
        else:
            rejected += 1
    if rejected:
        logger.warning("the vector store returned %d hit(s) outside the filter: dropped", rejected)

    accepted.sort(key=lambda hit: (-hit.score, hit.id))
    chunks: list[RetrievedChunk] = []
    malformed = 0
    seen: set[str] = set()
    for hit in accepted:
        chunk = _to_chunk(hit.id, hit.payload, hit.score, len(chunks) + 1)
        if chunk is None or hit.id in seen:
            malformed += 1
            continue
        seen.add(hit.id)
        chunks.append(chunk)
        if len(chunks) == top_k:
            break
    if malformed:
        logger.warning("%d search hit(s) had no usable payload: skipped", malformed)
    return RetrievalResult(chunks, rejected, malformed, list(vector))


async def read_document(
    *,
    store: VectorStore,
    document_id: UUID,
    allowed_folder_ids: Sequence[UUID],
    limit: int,
) -> RetrievalResult:
    """The first `limit` chunks of ONE document (M6, `summarize_document`), inside the folders the
    caller may read. Two rules, as in `retrieve`:

    * No folders means no read: the store is not called ("no folders" is never "every folder").
    * The store is asked to filter by the document id AND the folders, but its answer is not
      trusted: a chunk of another document or another folder is dropped here and counted.

    The chunks are numbered 1, 2, ... in chunk order, the numbers the answer cites with `[n]`.
    """
    folders = sorted(set(allowed_folder_ids), key=str)
    allowed = {str(folder_id) for folder_id in folders}
    if not allowed or limit < 1:
        return RetrievalResult([])

    stored = await store.document_chunks(document_id, folders, limit)

    wanted = str(document_id)
    accepted: list[StoredChunk] = []
    rejected = 0
    for item in stored:
        if item.payload.get("folderId") in allowed and item.payload.get("documentId") == wanted:
            accepted.append(item)
        else:
            rejected += 1
    if rejected:
        logger.warning(
            "the vector store returned %d chunk(s) outside the filter: dropped", rejected
        )

    chunks: list[RetrievedChunk] = []
    malformed = 0
    seen: set[str] = set()
    for item in sorted(accepted, key=_chunk_order):
        chunk = _to_chunk(item.id, item.payload, 1.0, len(chunks) + 1)
        if chunk is None or item.id in seen:
            malformed += 1
            continue
        seen.add(item.id)
        chunks.append(chunk)
        if len(chunks) == limit:
            break
    if malformed:
        logger.warning("%d stored chunk(s) had no usable payload: skipped", malformed)
    return RetrievalResult(chunks, rejected, malformed)


def _chunk_order(item: StoredChunk) -> tuple[int, str]:
    number = item.payload.get("chunkNo")
    return (number if isinstance(number, int) else 0, item.id)


def _to_chunk(
    chunk_id: str, payload: dict[str, Any], score: float, n: int
) -> RetrievedChunk | None:
    text, document_id, folder_id = (
        payload.get("text"),
        payload.get("documentId"),
        payload.get("folderId"),
    )
    file_name, page, chunk_no = payload.get("fileName"), payload.get("page"), payload.get("chunkNo")
    if not (
        isinstance(text, str)
        and isinstance(document_id, str)
        and isinstance(folder_id, str)
        and isinstance(file_name, str)
        and isinstance(page, int)
        and isinstance(chunk_no, int)
    ):
        return None  # a malformed point is skipped, never shown
    return RetrievedChunk(
        n=n,
        chunk_id=chunk_id,
        document_id=document_id,
        folder_id=folder_id,
        file_name=file_name,
        page=page,
        chunk_no=chunk_no,
        text=text,
        score=score,
        injection_suspected=bool(payload.get("injectionSuspected", False)),
    )
