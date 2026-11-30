"""Qdrant (Apache-2.0) as the vector store (spec 4.5).

One collection, cosine distance, the embedding size taken from the model. Payload indexes on the
fields every query or delete filters by: `folderId` (the permission filter of M3), `documentId`
and `chunkNo`. Ids are UUIDv5 values supplied by the caller, so writing a chunk twice replaces it.
"""

from collections.abc import Sequence
from uuid import UUID

from qdrant_client import AsyncQdrantClient
from qdrant_client.models import (
    Direction,
    Distance,
    FieldCondition,
    Filter,
    FilterSelector,
    MatchAny,
    MatchValue,
    OrderBy,
    PayloadSchemaType,
    PointStruct,
    Range,
    VectorParams,
)

from app.adapters.vectorstore.base import ChunkPoint, SearchHit, StoredChunk
from app.core.errors import PermanentIngestionError


def create_qdrant_client(url: str, api_key: str | None) -> AsyncQdrantClient:
    """The one place the Qdrant client is built. `trust_env=False`: the Qdrant key goes to the
    store on the internal network, never through a proxy that an HTTP(S)_PROXY variable (set for
    the Gemini egress) would put in the way. The client honours those variables by default.
    `check_compatibility=False`: the client's start-up version check runs in a thread with its
    own `httpx.get`, which ignores `trust_env=False` and would send the api-key header through
    such a proxy; it only warns about a client and server version mismatch."""
    return AsyncQdrantClient(url=url, api_key=api_key, trust_env=False, check_compatibility=False)


INDEXED_FIELDS: dict[str, PayloadSchemaType] = {
    "folderId": PayloadSchemaType.KEYWORD,
    "documentId": PayloadSchemaType.KEYWORD,
    "chunkNo": PayloadSchemaType.INTEGER,
}


class QdrantVectorStore:
    def __init__(self, client: AsyncQdrantClient, *, collection: str, batch_size: int = 64) -> None:
        self._client = client
        self._collection = collection
        self._batch_size = max(1, batch_size)
        self._ready_dimension: int | None = None

    async def ensure_collection(self, dimension: int) -> None:
        if self._ready_dimension == dimension:
            return

        if not await self._client.collection_exists(self._collection):
            try:
                await self._client.create_collection(
                    self._collection,
                    vectors_config=VectorParams(size=dimension, distance=Distance.COSINE),
                )
            except Exception:
                # Another worker may have created it a moment ago; anything else resurfaces below.
                if not await self._client.collection_exists(self._collection):
                    raise

        await self._check_dimension(dimension)
        await self._ensure_payload_indexes()
        self._ready_dimension = dimension

    async def _ensure_payload_indexes(self) -> None:
        # Not only for a collection this process created: a crash between creating the collection
        # and its indexes (or another worker's) would otherwise leave them missing for good.
        info = await self._client.get_collection(self._collection)
        for field, schema in INDEXED_FIELDS.items():
            if field not in info.payload_schema:
                await self._client.create_payload_index(self._collection, field, schema)

    async def upsert(self, points: Sequence[ChunkPoint]) -> None:
        try:
            for start in range(0, len(points), self._batch_size):
                batch = points[start : start + self._batch_size]
                await self._client.upsert(
                    self._collection,
                    points=[
                        PointStruct(id=p.id, vector=p.vector, payload=p.payload) for p in batch
                    ],
                    wait=True,
                )
        except Exception:
            self._ready_dimension = None  # the collection may be gone: check again next time
            raise

    async def delete_document(self, document_id: UUID) -> None:
        await self._delete(Filter(must=[_document(document_id)]))

    async def delete_chunks_from(self, document_id: UUID, first_chunk_no: int) -> None:
        await self._delete(
            Filter(
                must=[
                    _document(document_id),
                    FieldCondition(key="chunkNo", range=Range(gte=first_chunk_no)),
                ]
            )
        )

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        # The permission filter. Nothing readable means nothing to ask: an empty `MatchAny` could
        # be read as "no condition" by a careless caller, so the store is not queried at all.
        allowed = sorted({str(folder_id) for folder_id in folder_ids})
        if not allowed or top_k < 1:
            return []
        if not await self._client.collection_exists(self._collection):
            return []  # nothing has been ingested yet

        response = await self._client.query_points(
            self._collection,
            query=list(vector),
            query_filter=Filter(must=[FieldCondition(key="folderId", match=MatchAny(any=allowed))]),
            limit=top_k,
            score_threshold=score_threshold,
            with_payload=True,
        )
        return [
            SearchHit(str(point.id), point.score, dict(point.payload or {}))
            for point in response.points
        ]

    async def document_chunks(
        self, document_id: UUID, folder_ids: Sequence[UUID], limit: int
    ) -> list[StoredChunk]:
        # The permission filter again, now with the document id: both conditions must hold. An empty
        # folder list means nothing is readable, so the store is not queried at all.
        allowed = sorted({str(folder_id) for folder_id in folder_ids})
        if not allowed or limit < 1:
            return []
        if not await self._client.collection_exists(self._collection):
            return []  # nothing has been ingested yet

        points, _ = await self._client.scroll(
            self._collection,
            scroll_filter=Filter(
                must=[
                    _document(document_id),
                    FieldCondition(key="folderId", match=MatchAny(any=allowed)),
                ]
            ),
            limit=limit,
            with_payload=True,
            with_vectors=False,
            order_by=OrderBy(key="chunkNo", direction=Direction.ASC),  # the start of the document
        )
        return [StoredChunk(str(point.id), dict(point.payload or {})) for point in points]

    async def _delete(self, condition: Filter) -> None:
        await self._client.delete(
            self._collection, points_selector=FilterSelector(filter=condition), wait=True
        )

    async def _check_dimension(self, dimension: int) -> None:
        info = await self._client.get_collection(self._collection)
        vectors = info.config.params.vectors
        size = vectors.size if isinstance(vectors, VectorParams) else None
        if size != dimension:
            raise PermanentIngestionError("VectorStore.DimensionMismatch")


def _document(document_id: UUID) -> FieldCondition:
    return FieldCondition(key="documentId", match=MatchValue(value=str(document_id)))
