from collections.abc import Sequence
from dataclasses import dataclass
from typing import Any, Protocol
from uuid import UUID


@dataclass(frozen=True, slots=True)
class ChunkPoint:
    id: str
    vector: list[float]
    payload: dict[str, Any]


@dataclass(frozen=True, slots=True)
class SearchHit:
    id: str
    score: float  # cosine similarity: higher is closer
    payload: dict[str, Any]


@dataclass(frozen=True, slots=True)
class StoredChunk:
    """A stored chunk read by id, not found by similarity: there is no score."""

    id: str
    payload: dict[str, Any]


class VectorStore(Protocol):
    async def ensure_collection(self, dimension: int) -> None: ...

    async def upsert(self, points: Sequence[ChunkPoint]) -> None: ...

    async def delete_document(self, document_id: UUID) -> None: ...

    async def delete_chunks_from(self, document_id: UUID, first_chunk_no: int) -> None:
        """Removes the document's chunks numbered `first_chunk_no` and above (a shorter re-run)."""
        ...

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        """The `top_k` closest chunks **inside `folder_ids`**, best first, none below the threshold.

        This is the permission filter of spec component 3: an empty `folder_ids` returns nothing
        (never "every folder") and the store is not even queried.
        """
        ...

    async def document_chunks(
        self, document_id: UUID, folder_ids: Sequence[UUID], limit: int
    ) -> list[StoredChunk]:
        """The first `limit` chunks (by chunk number) of ONE document, **inside `folder_ids`**.

        Filtered by BOTH the document id and the folder ids (M6, `summarize_document`): a document
        in a folder the caller cannot read is exactly as absent as one that does not exist. An empty
        `folder_ids` returns nothing (never "every folder") and the store is not even queried.
        """
        ...
