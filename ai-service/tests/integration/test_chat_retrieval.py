"""Retrieval against a real Qdrant server (needs QDRANT_URL; run with `pytest -m integration`).

The unit tests run the same adapter on qdrant-client's local engine. What only a server proves:
the `MatchAny` filter on the `folderId` payload index, the score threshold and the result order.
"""

import uuid
from collections.abc import AsyncIterator

import pytest
from qdrant_client import AsyncQdrantClient

from app.adapters.llm.fake import FakeLlmClient
from app.adapters.vectorstore.qdrant_store import QdrantVectorStore
from app.core.chat_models import DoneEvent
from tests.chat_helpers import (
    FINANCE_FOLDER,
    HR_FOLDER,
    LEGAL_FOLDER,
    VOCABULARY,
    KeywordEmbedder,
    answering,
    chunk_point,
    collect_events,
    make_request,
    orchestrator_for,
    streamed_text,
)
from tests.integration.conftest import Services

pytestmark = pytest.mark.integration

DIMENSION = len(VOCABULARY) + 1


@pytest.fixture
async def store(services: Services) -> AsyncIterator[QdrantVectorStore]:
    client = AsyncQdrantClient(url=services.qdrant_url, api_key=services.qdrant_api_key)
    collection = f"chat_retrieval_{uuid.uuid4().hex[:12]}"
    store = QdrantVectorStore(client, collection=collection)
    await store.ensure_collection(DIMENSION)
    await store.upsert(
        [
            chunk_point(folder=HR_FOLDER, text="leave policy days", file_name="hr.pdf", page=2),
            chunk_point(folder=FINANCE_FOLDER, text="leave policy days", file_name="fin.pdf"),
            chunk_point(folder=LEGAL_FOLDER, text="leave policy", file_name="legal.pdf"),
            chunk_point(folder=HR_FOLDER, text="holiday travel budget", file_name="far.pdf"),
        ]
    )
    yield store
    await client.delete_collection(collection)
    await client.close()


def query() -> list[float]:
    return KeywordEmbedder()._vector("leave policy days")


async def test_only_chunks_inside_the_allowed_folders_come_back(store: QdrantVectorStore) -> None:
    hits = await store.search(query(), [HR_FOLDER], 10, None)

    assert {hit.payload["fileName"] for hit in hits} == {"hr.pdf", "far.pdf"}


async def test_several_folders_match_and_the_best_chunk_comes_first(
    store: QdrantVectorStore,
) -> None:
    hits = await store.search(query(), [FINANCE_FOLDER, LEGAL_FOLDER], 10, None)

    assert [hit.payload["fileName"] for hit in hits] == ["fin.pdf", "legal.pdf"]
    assert hits[0].score >= hits[1].score


async def test_nothing_readable_finds_nothing_and_the_threshold_cuts_weak_matches(
    store: QdrantVectorStore,
) -> None:
    assert await store.search(query(), [], 10, None) == []
    assert await store.search(query(), [uuid.uuid4()], 10, None) == []
    weak = await store.search(query(), [HR_FOLDER], 10, 0.5)
    assert [hit.payload["fileName"] for hit in weak] == ["hr.pdf"]


async def test_a_whole_turn_answers_from_the_real_store_and_only_from_readable_folders(
    store: QdrantVectorStore,
) -> None:
    llm = FakeLlmClient([answering("Twenty days [1].")])

    events = await collect_events(
        orchestrator_for(store, llm),
        make_request(folders=(FINANCE_FOLDER,)),
    )

    assert streamed_text(events) == "Twenty days [1]."
    assert "hr.pdf" not in llm.prompts("answer")[0]
    assert isinstance(events[-1], DoneEvent)
