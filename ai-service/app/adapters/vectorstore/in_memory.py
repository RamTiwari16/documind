"""A vector store that lives in a dict: for unit tests of the services (spec 4.3)."""

import math
from collections.abc import Sequence
from uuid import UUID

from app.adapters.vectorstore.base import ChunkPoint, SearchHit, StoredChunk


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

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        allowed = {str(folder_id) for folder_id in folder_ids}
        if not allowed or top_k < 1:
            return []
        hits = [
            SearchHit(point.id, _cosine(vector, point.vector), point.payload)
            for point in self.points.values()
            if point.payload.get("folderId") in allowed
        ]
        if score_threshold is not None:
            hits = [hit for hit in hits if hit.score >= score_threshold]
        hits.sort(key=lambda hit: (-hit.score, hit.id))
        return hits[:top_k]

    async def document_chunks(
        self, document_id: UUID, folder_ids: Sequence[UUID], limit: int
    ) -> list[StoredChunk]:
        allowed = {str(folder_id) for folder_id in folder_ids}
        if not allowed or limit < 1:
            return []
        found = [
            point
            for point in self.points.values()
            if point.payload.get("documentId") == str(document_id)
            and point.payload.get("folderId") in allowed
        ]
        found.sort(key=lambda point: point.payload["chunkNo"])
        return [StoredChunk(point.id, point.payload) for point in found[:limit]]

    def of_document(self, document_id: UUID) -> list[ChunkPoint]:
        found = [p for p in self.points.values() if p.payload["documentId"] == str(document_id)]
        return sorted(found, key=lambda point: point.payload["chunkNo"])


def _cosine(left: Sequence[float], right: Sequence[float]) -> float:
    dot = sum(a * b for a, b in zip(left, right, strict=False))
    norm = math.sqrt(sum(a * a for a in left)) * math.sqrt(sum(b * b for b in right))
    return dot / norm if norm else 0.0
