"""`document_chunks` against a real Qdrant server (needs QDRANT_URL; `pytest -m integration`).

The unit tests (`tests/unit/test_document_chunks.py`) run the same adapter on qdrant-client's local
engine. What only a server proves: the two-condition filter on the `documentId` and `folderId`
payload indexes, and `order_by` on the `chunkNo` integer index returning the FIRST chunks.
"""

import uuid
from collections.abc import AsyncIterator

import pytest
from qdrant_client import AsyncQdrantClient

from app.adapters.vectorstore.qdrant_store import QdrantVectorStore
from tests.chat_helpers import FINANCE_FOLDER, HR_FOLDER, VOCABULARY, chunk_point
from tests.integration.conftest import Services
from tests.tool_helpers import DOC_UUID

pytestmark = pytest.mark.integration

DIMENSION = len(VOCABULARY) + 1


@pytest.fixture
async def store(services: Services) -> AsyncIterator[QdrantVectorStore]:
    client = AsyncQdrantClient(url=services.qdrant_url, api_key=services.qdrant_api_key)
    collection = f"document_chunks_{uuid.uuid4().hex[:12]}"
    store = QdrantVectorStore(client, collection=collection)
    await store.ensure_collection(DIMENSION)
    await store.upsert(
        [
            chunk_point(
                folder=HR_FOLDER, text="leave", file_name="a.pdf", chunk_no=n, document=DOC_UUID
            )
            for n in (4, 0, 3, 1, 2)
        ]
        + [chunk_point(folder=FINANCE_FOLDER, text="budget", file_name="b.pdf")]
    )
    yield store
    await client.delete_collection(collection)
    await client.close()


async def test_the_first_chunks_of_the_document_come_back_in_order(
    store: QdrantVectorStore,
) -> None:
    chunks = await store.document_chunks(DOC_UUID, [HR_FOLDER], 3)

    assert [chunk.payload["chunkNo"] for chunk in chunks] == [0, 1, 2]


async def test_a_folder_the_caller_cannot_read_gives_nothing(store: QdrantVectorStore) -> None:
    assert await store.document_chunks(DOC_UUID, [FINANCE_FOLDER], 10) == []
    assert await store.document_chunks(DOC_UUID, [], 10) == []
