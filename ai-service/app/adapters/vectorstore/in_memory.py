"""A vector store that lives in a dict: for unit tests of the services (spec 4.3)."""

from collections.abc import Sequence
from uuid import UUID

from app.adapters.vectorstore.base import ChunkPoint


class InMemoryVectorStore:
    def __init__(self) -> None:
        self.points: dict[str, ChunkPoint] = {}
        self.dimension: int | None = None

    async def ensure_collection(self, dimension: int) -> None:
        self.dimension = dimension

    async def upsert(self, points: Sequence[ChunkPoint]) -> None:
        for point in points:
            self.points[point.id] = point

    async def delete_document(self, document_id: UUID) -> None:
        self.points = {
            key: point
            for key, point in self.points.items()
            if point.payload["documentId"] != str(document_id)
        }

    async def delete_chunks_from(self, document_id: UUID, first_chunk_no: int) -> None:
        self.points = {
            key: point
            for key, point in self.points.items()
            if not (
                point.payload["documentId"] == str(document_id)
                and point.payload["chunkNo"] >= first_chunk_no
            )
        }

    def of_document(self, document_id: UUID) -> list[ChunkPoint]:
        found = [p for p in self.points.values() if p.payload["documentId"] == str(document_id)]
        return sorted(found, key=lambda point: point.payload["chunkNo"])
