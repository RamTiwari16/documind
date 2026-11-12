from collections.abc import Sequence
from dataclasses import dataclass
from typing import Any, Protocol
from uuid import UUID


@dataclass(frozen=True, slots=True)
class ChunkPoint:
    id: str
    vector: list[float]
    payload: dict[str, Any]


class VectorStore(Protocol):
    async def ensure_collection(self, dimension: int) -> None: ...

    async def upsert(self, points: Sequence[ChunkPoint]) -> None: ...

    async def delete_document(self, document_id: UUID) -> None: ...

    async def delete_chunks_from(self, document_id: UUID, first_chunk_no: int) -> None:
        """Removes the document's chunks numbered `first_chunk_no` and above (a shorter re-run)."""
        ...
