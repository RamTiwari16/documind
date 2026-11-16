"""The Qdrant search (C2), on qdrant-client's local in-memory engine: the folder filter is real."""

import uuid
from collections.abc import AsyncIterator

import pytest
from qdrant_client import AsyncQdrantClient

from app.adapters.vectorstore.qdrant_store import QdrantVectorStore
from tests.chat_helpers import (
    FINANCE_FOLDER,
    HR_FOLDER,
    LEGAL_FOLDER,
    VOCABULARY,
    KeywordEmbedder,
    chunk_point,
)

COLLECTION = "search_test"
DIMENSION = len(VOCABULARY) + 1


@pytest.fixture
async def client() -> AsyncIterator[AsyncQdrantClient]:
    qdrant = AsyncQdrantClient(":memory:")
    yield qdrant
    await qdrant.close()


@pytest.fixture
async def store(client: AsyncQdrantClient) -> QdrantVectorStore:
    store = QdrantVectorStore(client, collection=COLLECTION)
    await store.ensure_collection(DIMENSION)
    await store.upsert(
        [
            chunk_point(folder=HR_FOLDER, text="leave policy days", file_name="hr.pdf", page=2),
            chunk_point(folder=FINANCE_FOLDER, text="leave policy days", file_name="fin.pdf"),
            chunk_point(folder=LEGAL_FOLDER, text="leave policy", file_name="legal.pdf"),
            chunk_point(folder=HR_FOLDER, text="holiday travel budget", file_name="far.pdf"),
        ]
    )
    return store


def query() -> list[float]:
    return KeywordEmbedder()._vector("leave policy days")


async def test_only_chunks_inside_the_allowed_folders_are_found(store: QdrantVectorStore) -> None:
    hits = await store.search(query(), [HR_FOLDER], 10, None)

    assert {hit.payload["folderId"] for hit in hits} == {str(HR_FOLDER)}
    assert {hit.payload["fileName"] for hit in hits} == {"hr.pdf", "far.pdf"}


async def test_several_folders_are_matched_with_any_of(store: QdrantVectorStore) -> None:
    hits = await store.search(query(), [FINANCE_FOLDER, LEGAL_FOLDER], 10, None)

    assert {hit.payload["fileName"] for hit in hits} == {"fin.pdf", "legal.pdf"}


async def test_a_user_without_access_gets_zero_chunks(store: QdrantVectorStore) -> None:
    assert await store.search(query(), [uuid.uuid4()], 10, None) == []


async def test_empty_folder_ids_returns_nothing_and_does_not_query_qdrant(
    client: AsyncQdrantClient, store: QdrantVectorStore, monkeypatch: pytest.MonkeyPatch
) -> None:
    async def forbidden(*args: object, **kwargs: object) -> None:
        raise AssertionError("Qdrant must not be queried without folders")

    monkeypatch.setattr(client, "query_points", forbidden)
    monkeypatch.setattr(client, "collection_exists", forbidden)

    assert await store.search(query(), [], 10, None) == []
    assert await store.search(query(), [HR_FOLDER], 0, None) == []


async def test_the_query_carries_a_folder_filter_whatever_the_caller_passes(
    client: AsyncQdrantClient, store: QdrantVectorStore, monkeypatch: pytest.MonkeyPatch
) -> None:
    seen: dict[str, object] = {}
    real = client.query_points

    async def spy(collection_name: str, **kwargs: object) -> object:
        seen.update(kwargs)
        return await real(collection_name, **kwargs)  # type: ignore[arg-type]

    monkeypatch.setattr(client, "query_points", spy)

    await store.search(query(), [HR_FOLDER, FINANCE_FOLDER, HR_FOLDER], 3, 0.1)

    condition = seen["query_filter"].must[0]  # type: ignore[attr-defined]
    assert condition.key == "folderId"
    assert sorted(condition.match.any) == sorted([str(HR_FOLDER), str(FINANCE_FOLDER)])
    assert seen["limit"] == 3
    assert seen["score_threshold"] == 0.1
    assert seen["with_payload"] is True


async def test_results_are_best_first_and_respect_top_k(store: QdrantVectorStore) -> None:
    hits = await store.search(query(), [HR_FOLDER, FINANCE_FOLDER, LEGAL_FOLDER], 2, None)

    assert len(hits) == 2
    assert hits[0].score >= hits[1].score
    assert hits[0].payload["fileName"] in {"hr.pdf", "fin.pdf"}  # the exact matches


async def test_the_score_threshold_cuts_weak_matches(store: QdrantVectorStore) -> None:
    hits = await store.search(query(), [HR_FOLDER], 10, 0.5)

    assert [hit.payload["fileName"] for hit in hits] == ["hr.pdf"]


async def test_a_hit_carries_its_id_score_and_payload(store: QdrantVectorStore) -> None:
    [hit] = await store.search(query(), [HR_FOLDER], 1, 0.5)

    assert isinstance(hit.id, str)
    assert hit.score == pytest.approx(1.0)
    assert hit.payload["page"] == 2
    assert hit.payload["text"] == "leave policy days"


async def test_searching_before_anything_was_ingested_finds_nothing(
    client: AsyncQdrantClient,
) -> None:
    empty = QdrantVectorStore(client, collection="never_created")

    assert await empty.search(query(), [HR_FOLDER], 5, None) == []
