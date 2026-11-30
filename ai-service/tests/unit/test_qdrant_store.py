"""The real Qdrant adapter, run on qdrant-client's local in-memory engine (no server)."""

import asyncio
import uuid
from collections.abc import AsyncIterator
from pathlib import Path

import pytest
from qdrant_client import AsyncQdrantClient
from qdrant_client.models import Distance

from app.adapters.vectorstore import qdrant_store
from app.adapters.vectorstore.base import ChunkPoint
from app.adapters.vectorstore.qdrant_store import QdrantVectorStore
from app.core.errors import PermanentIngestionError
from app.core.ids import point_id

COLLECTION = "chunks_test"
DOC_A = uuid.UUID("11111111-1111-4111-8111-111111111111")
DOC_B = uuid.UUID("22222222-2222-4222-8222-222222222222")
FOLDER = "b7d5a2a8-77a6-4d65-8a40-2a6b0f4f2a10"
DIMENSION = 4


def _point(document: uuid.UUID, chunk_no: int, text: str = "text") -> ChunkPoint:
    return ChunkPoint(
        id=point_id(document, chunk_no),
        vector=[0.1 * (chunk_no + 1), 0.2, 0.3, 0.4],
        payload={
            "documentId": str(document),
            "folderId": FOLDER,
            "fileName": "policy.pdf",
            "page": 1,
            "chunkNo": chunk_no,
            "text": text,
            "embeddingModel": "fake",
            "injectionSuspected": False,
        },
    )


@pytest.fixture
async def client() -> AsyncIterator[AsyncQdrantClient]:
    qdrant = AsyncQdrantClient(":memory:")
    yield qdrant
    await qdrant.close()


@pytest.fixture
async def store(client: AsyncQdrantClient) -> QdrantVectorStore:
    store = QdrantVectorStore(client, collection=COLLECTION, batch_size=64)
    await store.ensure_collection(DIMENSION)
    return store


async def _stored(client: AsyncQdrantClient, document: uuid.UUID | None = None) -> list[int]:
    found, _ = await client.scroll(COLLECTION, limit=1000, with_payload=True)
    return sorted(
        point.payload["chunkNo"]
        for point in found
        if point.payload and (document is None or point.payload["documentId"] == str(document))
    )


async def test_the_collection_is_created_with_the_embedding_size_and_cosine_distance(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    info = await client.get_collection(COLLECTION)

    vectors = info.config.params.vectors
    assert vectors is not None
    assert not isinstance(vectors, dict)
    assert vectors.size == DIMENSION
    assert vectors.distance == Distance.COSINE


async def test_ensuring_the_collection_twice_is_harmless(store: QdrantVectorStore) -> None:
    await store.ensure_collection(DIMENSION)
    await store.ensure_collection(DIMENSION)


async def test_a_collection_built_with_another_embedding_size_is_refused(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    other = QdrantVectorStore(client, collection=COLLECTION, batch_size=64)

    with pytest.raises(PermanentIngestionError) as error:
        await other.ensure_collection(DIMENSION + 1)

    assert error.value.code == "VectorStore.DimensionMismatch"


async def test_points_are_stored_with_their_payload(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    await store.upsert([_point(DOC_A, 0, "hello"), _point(DOC_A, 1, "world")])

    [first, second] = await client.retrieve(
        COLLECTION, ids=[point_id(DOC_A, 0), point_id(DOC_A, 1)], with_payload=True
    )
    assert first.payload is not None
    assert first.payload["text"] == "hello"
    assert first.payload["folderId"] == FOLDER
    assert first.payload["injectionSuspected"] is False
    assert second.payload is not None
    assert second.payload["chunkNo"] == 1


async def test_writing_the_same_chunk_again_replaces_it(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    await store.upsert([_point(DOC_A, 0, "old")])
    await store.upsert([_point(DOC_A, 0, "new")])

    [only] = await client.retrieve(COLLECTION, ids=[point_id(DOC_A, 0)], with_payload=True)
    assert only.payload is not None
    assert only.payload["text"] == "new"
    assert await _stored(client) == [0]


async def test_many_points_are_written_in_batches(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    await store.upsert([_point(DOC_A, n) for n in range(150)])

    assert await _stored(client, DOC_A) == list(range(150))


async def test_writing_nothing_is_harmless(store: QdrantVectorStore) -> None:
    await store.upsert([])


async def test_deleting_a_document_leaves_the_others(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    await store.upsert([_point(DOC_A, 0), _point(DOC_A, 1), _point(DOC_B, 0)])

    await store.delete_document(DOC_A)

    assert await _stored(client, DOC_A) == []
    assert await _stored(client, DOC_B) == [0]


async def test_a_shorter_rerun_removes_only_the_higher_chunks_of_that_document(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    await store.upsert([_point(DOC_A, n) for n in range(6)] + [_point(DOC_B, n) for n in range(6)])

    await store.delete_chunks_from(DOC_A, 3)

    assert await _stored(client, DOC_A) == [0, 1, 2]
    assert await _stored(client, DOC_B) == [0, 1, 2, 3, 4, 5]


async def test_every_worker_ensures_the_payload_indexes_not_only_the_one_that_made_the_collection(
    client: AsyncQdrantClient, store: QdrantVectorStore, monkeypatch: pytest.MonkeyPatch
) -> None:
    created: list[str] = []

    async def record(collection_name: str, field_name: str, field_schema: object = None) -> None:
        created.append(field_name)

    monkeypatch.setattr(client, "create_payload_index", record)
    another_worker = QdrantVectorStore(client, collection=COLLECTION, batch_size=64)

    await another_worker.ensure_collection(DIMENSION)

    # qdrant-client's local engine reports no payload schema, so every index looks missing here.
    assert sorted(created) == ["chunkNo", "documentId", "folderId"]


async def test_only_the_missing_payload_indexes_are_created(
    client: AsyncQdrantClient, store: QdrantVectorStore, monkeypatch: pytest.MonkeyPatch
) -> None:
    created: list[str] = []
    real_get = client.get_collection

    async def with_two_indexes(collection_name: str) -> object:
        info = await real_get(collection_name)
        return info.model_copy(
            update={"payload_schema": {"folderId": object(), "chunkNo": object()}}
        )

    async def record(collection_name: str, field_name: str, field_schema: object = None) -> None:
        created.append(field_name)

    monkeypatch.setattr(client, "get_collection", with_two_indexes)
    monkeypatch.setattr(client, "create_payload_index", record)
    another_worker = QdrantVectorStore(client, collection=COLLECTION, batch_size=64)

    await another_worker.ensure_collection(DIMENSION)

    assert created == ["documentId"]


async def test_a_collection_that_disappears_is_created_again_after_a_failed_write(
    client: AsyncQdrantClient, store: QdrantVectorStore
) -> None:
    await client.delete_collection(COLLECTION)

    with pytest.raises(Exception):  # noqa: B017, PT011 (qdrant-client raises its own error type)
        await store.upsert([_point(DOC_A, 0)])
    await store.ensure_collection(DIMENSION)

    assert await client.collection_exists(COLLECTION)


def test_the_qdrant_client_is_built_without_proxy_support(monkeypatch: pytest.MonkeyPatch) -> None:
    seen: dict[str, object] = {}

    class Recorder:
        def __init__(self, **kwargs: object) -> None:
            seen.update(kwargs)

    monkeypatch.setattr(qdrant_store, "AsyncQdrantClient", Recorder)

    qdrant_store.create_qdrant_client("http://qdrant:6333", "a-key")

    assert seen == {
        "url": "http://qdrant:6333",
        "api_key": "a-key",
        "trust_env": False,
        "check_compatibility": False,
    }


def test_no_other_module_builds_a_qdrant_client_directly() -> None:
    app = Path(__file__).resolve().parents[2] / "app"
    offenders = [
        str(path.relative_to(app))
        for path in app.rglob("*.py")
        if path.name != "qdrant_store.py" and "AsyncQdrantClient(" in path.read_text("utf-8")
    ]

    assert offenders == []


async def test_the_start_up_check_does_not_send_the_api_key_through_a_proxy(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """The client's version check is a thread with its own request: it must not run."""
    connections: list[bytes] = []

    async def record(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        connections.append(await reader.read(2048))
        writer.close()

    proxy = await asyncio.start_server(record, "127.0.0.1", 0)
    port = proxy.sockets[0].getsockname()[1]
    monkeypatch.setenv("HTTP_PROXY", f"http://127.0.0.1:{port}")
    monkeypatch.setenv("http_proxy", f"http://127.0.0.1:{port}")
    monkeypatch.delenv("NO_PROXY", raising=False)
    monkeypatch.delenv("no_proxy", raising=False)
    try:
        client = qdrant_store.create_qdrant_client("http://qdrant.invalid:6333", "SECRET-KEY-VALUE")
        await asyncio.sleep(0.5)  # a version-check thread would have connected long before this
        await client.close()
    finally:
        proxy.close()
        await proxy.wait_closed()

    assert connections == []
