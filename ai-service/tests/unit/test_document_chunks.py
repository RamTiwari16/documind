"""M6 P7 (the read of one document): `VectorStore.document_chunks(document_id, folder_ids, limit)`.

It is filtered by BOTH the document id and the folder ids. An empty folder list means nothing and
the store is not even queried (as for search); a document in a folder the caller cannot read is
exactly as absent as a document that does not exist. Checked on the in-memory store and on
qdrant-client's local engine, where the payload filter is real.
"""

import uuid
from collections.abc import AsyncIterator, Sequence
from unittest.mock import AsyncMock

import pytest
from qdrant_client import AsyncQdrantClient

from app.adapters.vectorstore.base import StoredChunk, VectorStore
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.adapters.vectorstore.qdrant_store import QdrantVectorStore
from app.core.retrieval import read_document
from tests.chat_helpers import (
    FINANCE_FOLDER,
    HR_FOLDER,
    LEGAL_FOLDER,
    VOCABULARY,
    chunk_point,
)
from tests.tool_helpers import DOC_UUID

DIMENSION = len(VOCABULARY) + 1
OTHER_DOC = uuid.UUID("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee")
SECRET_DOC = uuid.UUID("ffffffff-ffff-4fff-8fff-ffffffffffff")


def points() -> list:  # type: ignore[type-arg]
    return [
        # the document we read, in the HR folder, written out of order
        chunk_point(
            folder=HR_FOLDER,
            text="leave policy days",
            file_name="leave.pdf",
            page=2,
            chunk_no=2,
            document=DOC_UUID,
        ),
        chunk_point(
            folder=HR_FOLDER,
            text="leave policy",
            file_name="leave.pdf",
            page=1,
            chunk_no=0,
            document=DOC_UUID,
        ),
        chunk_point(
            folder=HR_FOLDER,
            text="leave days",
            file_name="leave.pdf",
            page=1,
            chunk_no=1,
            document=DOC_UUID,
        ),
        # another document of the same folder
        chunk_point(
            folder=HR_FOLDER, text="travel holiday", file_name="travel.pdf", document=OTHER_DOC
        ),
        # a document in a folder the caller will not be allowed to read
        chunk_point(
            folder=FINANCE_FOLDER,
            text="SECRET-FINANCE-FIGURES budget audit salary",
            file_name="budget.pdf",
            document=SECRET_DOC,
        ),
    ]


@pytest.fixture
async def qdrant() -> AsyncIterator[AsyncQdrantClient]:
    client = AsyncQdrantClient(":memory:")
    yield client
    await client.close()


@pytest.fixture(params=["memory", "qdrant"])
async def store(request: pytest.FixtureRequest, qdrant: AsyncQdrantClient) -> VectorStore:
    if request.param == "memory":
        memory = InMemoryVectorStore()
        await memory.ensure_collection(DIMENSION)
        await memory.upsert(points())
        return memory
    real = QdrantVectorStore(qdrant, collection="doc_read")
    await real.ensure_collection(DIMENSION)
    await real.upsert(points())
    return real


def chunk_numbers(chunks: Sequence[StoredChunk]) -> list[int]:
    return [chunk.payload["chunkNo"] for chunk in chunks]


async def test_it_returns_the_chunks_of_that_document_in_chunk_order(store: VectorStore) -> None:
    chunks = await store.document_chunks(DOC_UUID, [HR_FOLDER], 10)

    assert chunk_numbers(chunks) == [0, 1, 2]
    assert {chunk.payload["documentId"] for chunk in chunks} == {str(DOC_UUID)}


async def test_the_limit_keeps_the_first_chunks_of_the_document(store: VectorStore) -> None:
    chunks = await store.document_chunks(DOC_UUID, [HR_FOLDER], 2)

    assert chunk_numbers(chunks) == [0, 1]


async def test_a_document_in_a_folder_the_caller_cannot_read_is_not_found(
    store: VectorStore,
) -> None:
    assert await store.document_chunks(SECRET_DOC, [HR_FOLDER], 10) == []
    assert await store.document_chunks(SECRET_DOC, [HR_FOLDER, LEGAL_FOLDER], 10) == []
    assert chunk_numbers(await store.document_chunks(SECRET_DOC, [FINANCE_FOLDER], 10)) == [0]


async def test_the_right_folder_with_the_wrong_document_is_not_found(store: VectorStore) -> None:
    unknown = uuid.uuid4()

    assert await store.document_chunks(unknown, [HR_FOLDER, FINANCE_FOLDER], 10) == []


async def test_several_folders_are_matched_with_any_of(store: VectorStore) -> None:
    chunks = await store.document_chunks(DOC_UUID, [LEGAL_FOLDER, HR_FOLDER], 10)

    assert chunk_numbers(chunks) == [0, 1, 2]


async def test_an_empty_folder_list_returns_nothing_never_every_folder(store: VectorStore) -> None:
    assert await store.document_chunks(DOC_UUID, [], 10) == []


@pytest.mark.parametrize("limit", [0, -1])
async def test_a_limit_below_one_returns_nothing(store: VectorStore, limit: int) -> None:
    assert await store.document_chunks(DOC_UUID, [HR_FOLDER], limit) == []


async def test_the_qdrant_store_is_not_queried_at_all_for_an_empty_folder_list() -> None:
    client = AsyncMock(spec=AsyncQdrantClient)
    store = QdrantVectorStore(client, collection="never_asked")

    assert await store.document_chunks(DOC_UUID, [], 10) == []

    client.scroll.assert_not_called()
    client.query_points.assert_not_called()
    client.collection_exists.assert_not_called()


async def test_a_collection_that_does_not_exist_yet_has_no_chunks(
    qdrant: AsyncQdrantClient,
) -> None:
    store = QdrantVectorStore(qdrant, collection="nothing_ingested_yet")

    assert await store.document_chunks(DOC_UUID, [HR_FOLDER], 10) == []


async def test_the_qdrant_filter_names_both_the_document_and_the_folders() -> None:
    client = AsyncMock(spec=AsyncQdrantClient)
    client.collection_exists.return_value = True
    client.scroll.return_value = ([], None)
    store = QdrantVectorStore(client, collection="spied")

    await store.document_chunks(DOC_UUID, [HR_FOLDER, FINANCE_FOLDER], 7)

    [call] = client.scroll.await_args_list
    must = call.kwargs["scroll_filter"].must
    by_key = {condition.key: condition.match for condition in must}
    assert set(by_key) == {"documentId", "folderId"}
    assert by_key["documentId"].value == str(DOC_UUID)
    assert sorted(by_key["folderId"].any) == sorted([str(HR_FOLDER), str(FINANCE_FOLDER)])
    assert call.kwargs["limit"] == 7


# ---- the core function: it does not trust the store ---------------------------------------------


async def test_read_document_numbers_the_chunks_from_one_in_chunk_order(store: VectorStore) -> None:
    result = await read_document(
        store=store, document_id=DOC_UUID, allowed_folder_ids=[HR_FOLDER], limit=10
    )

    assert [chunk.n for chunk in result.chunks] == [1, 2, 3]
    assert [chunk.chunk_no for chunk in result.chunks] == [0, 1, 2]
    assert {chunk.file_name for chunk in result.chunks} == {"leave.pdf"}
    assert result.rejected_hits == 0


async def test_read_document_with_no_folders_does_not_call_the_store() -> None:
    store = AsyncMock(spec=VectorStore)

    result = await read_document(store=store, document_id=DOC_UUID, allowed_folder_ids=[], limit=10)

    assert result.chunks == []
    store.document_chunks.assert_not_called()


class LeakyReader(InMemoryVectorStore):
    """A faulty store that ignores both filters."""

    async def document_chunks(
        self, document_id: uuid.UUID, folder_ids: Sequence[uuid.UUID], limit: int
    ) -> list[StoredChunk]:
        return [StoredChunk(point.id, point.payload) for point in self.points.values()]


async def test_read_document_drops_what_a_faulty_store_returns_outside_the_filter() -> None:
    leaky = LeakyReader()
    await leaky.ensure_collection(DIMENSION)
    await leaky.upsert(points())

    result = await read_document(
        store=leaky, document_id=DOC_UUID, allowed_folder_ids=[HR_FOLDER], limit=10
    )

    assert {chunk.document_id for chunk in result.chunks} == {str(DOC_UUID)}
    assert {chunk.folder_id for chunk in result.chunks} == {str(HR_FOLDER)}
    assert result.rejected_hits == 2  # the other HR document and the finance document
    assert "SECRET" not in " ".join(chunk.text for chunk in result.chunks)


async def test_read_document_skips_a_point_without_the_payload_a_chunk_needs() -> None:
    memory = InMemoryVectorStore()
    await memory.ensure_collection(DIMENSION)
    broken = chunk_point(folder=HR_FOLDER, text="leave", file_name="x.pdf", document=DOC_UUID)
    del broken.payload["text"]
    await memory.upsert([broken, *points()[:1]])

    result = await read_document(
        store=memory, document_id=DOC_UUID, allowed_folder_ids=[HR_FOLDER], limit=10
    )

    assert len(result.chunks) == 1
    assert result.malformed_hits == 1
