"""Retrieval and the in-memory store (C2): filtered by folder first, an empty list means none."""

import uuid

from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.core.retrieval import retrieve
from tests.chat_helpers import (
    FINANCE_FOLDER,
    HR_FOLDER,
    LEGAL_FOLDER,
    KeywordEmbedder,
    LeakyStore,
    SpyStore,
    chunk_point,
    seeded_store,
)


async def search(
    store: InMemoryVectorStore,
    query: str = "leave policy days",
    *,
    folders: list[uuid.UUID] | None = None,
    top_k: int = 6,
    threshold: float = 0.3,
    embedder: KeywordEmbedder | None = None,
):  # type: ignore[no-untyped-def]
    return await retrieve(
        embedder=embedder or KeywordEmbedder(),
        store=store,
        query=query,
        allowed_folder_ids=[HR_FOLDER] if folders is None else folders,
        top_k=top_k,
        score_threshold=threshold,
    )


async def test_empty_allowed_folders_returns_no_chunks_and_calls_neither_embedder_nor_store() -> (
    None
):
    store = SpyStore()
    await store.upsert([chunk_point(folder=HR_FOLDER, text="leave policy days")])
    embedder = KeywordEmbedder()

    result = await search(store, folders=[], embedder=embedder)

    assert result.chunks == []
    assert store.searches == []
    assert embedder.query_calls == []


async def test_a_user_without_access_to_a_folder_gets_zero_chunks_from_it() -> None:
    store = await seeded_store(
        chunk_point(folder=HR_FOLDER, text="leave policy days"),
        chunk_point(folder=FINANCE_FOLDER, text="leave policy days days"),
    )

    result = await search(store, folders=[LEGAL_FOLDER])

    assert result.chunks == []


async def test_only_chunks_from_the_allowed_folders_come_back() -> None:
    store = await seeded_store(
        chunk_point(folder=HR_FOLDER, text="leave policy days", file_name="hr.pdf"),
        chunk_point(folder=FINANCE_FOLDER, text="leave policy days days", file_name="fin.pdf"),
        chunk_point(folder=LEGAL_FOLDER, text="leave policy", file_name="legal.pdf"),
    )

    result = await search(store, folders=[HR_FOLDER, LEGAL_FOLDER])

    assert sorted(chunk.file_name for chunk in result.chunks) == ["hr.pdf", "legal.pdf"]


async def test_chunks_are_ranked_best_first_and_numbered_from_one() -> None:
    store = await seeded_store(
        chunk_point(folder=HR_FOLDER, text="leave", file_name="weak.pdf"),
        chunk_point(folder=HR_FOLDER, text="leave policy days", file_name="best.pdf"),
        chunk_point(folder=HR_FOLDER, text="leave policy", file_name="middle.pdf"),
    )

    result = await search(store, threshold=0.0)

    assert [chunk.file_name for chunk in result.chunks] == ["best.pdf", "middle.pdf", "weak.pdf"]
    assert [chunk.n for chunk in result.chunks] == [1, 2, 3]
    scores = [chunk.score for chunk in result.chunks]
    assert scores == sorted(scores, reverse=True)


async def test_top_k_limits_the_number_of_chunks() -> None:
    store = await seeded_store(
        *(
            chunk_point(folder=HR_FOLDER, text="leave policy days", file_name=f"{n}.pdf")
            for n in range(10)
        )
    )

    result = await search(store, top_k=4)

    assert len(result.chunks) == 4


async def test_chunks_below_the_score_threshold_are_dropped() -> None:
    store = await seeded_store(
        chunk_point(folder=HR_FOLDER, text="leave policy days"),
        chunk_point(folder=HR_FOLDER, text="holiday travel budget", file_name="other.pdf"),
    )

    result = await search(store, threshold=0.5)

    assert [chunk.file_name for chunk in result.chunks] == ["policy.pdf"]


async def test_the_chunk_carries_what_the_citation_and_the_prompt_need() -> None:
    document = uuid.uuid4()
    store = await seeded_store(
        chunk_point(
            folder=HR_FOLDER,
            text="leave policy days",
            file_name="leave.pdf",
            page=9,
            chunk_no=4,
            document=document,
            injection=True,
        )
    )

    [chunk] = (await search(store)).chunks

    assert chunk.document_id == str(document)
    assert chunk.folder_id == str(HR_FOLDER)
    assert (chunk.file_name, chunk.page, chunk.chunk_no) == ("leave.pdf", 9, 4)
    assert chunk.text == "leave policy days"
    assert chunk.injection_suspected is True


async def test_a_store_that_ignores_the_filter_is_not_trusted() -> None:
    store = LeakyStore()
    await store.upsert(
        [
            chunk_point(folder=HR_FOLDER, text="leave policy days", file_name="hr.pdf"),
            chunk_point(folder=FINANCE_FOLDER, text="leave policy days", file_name="fin.pdf"),
            chunk_point(folder=LEGAL_FOLDER, text="leave policy days", file_name="legal.pdf"),
        ]
    )

    result = await search(store, folders=[HR_FOLDER])

    assert [chunk.file_name for chunk in result.chunks] == ["hr.pdf"]
    assert result.rejected_hits == 2


async def test_a_store_that_ignores_the_threshold_is_not_trusted_either() -> None:
    store = LeakyStore()
    await store.upsert([chunk_point(folder=HR_FOLDER, text="holiday travel budget")])

    result = await search(store, threshold=0.9)

    assert result.chunks == []
    assert result.rejected_hits == 1


async def test_points_without_the_payload_a_chunk_needs_are_skipped() -> None:
    store = await seeded_store(chunk_point(folder=HR_FOLDER, text="leave policy days"))
    broken = chunk_point(folder=HR_FOLDER, text="leave policy days", file_name="broken.pdf")
    del broken.payload["page"]
    await store.upsert([broken])

    result = await search(store)

    assert [chunk.file_name for chunk in result.chunks] == ["policy.pdf"]
    assert result.malformed_hits == 1


async def test_a_blank_query_searches_nothing() -> None:
    store = SpyStore()
    await store.upsert([chunk_point(folder=HR_FOLDER, text="leave policy days")])

    result = await search(store, query="   ")

    assert result.chunks == []
    assert store.searches == []


async def test_the_same_folder_listed_twice_is_asked_for_once() -> None:
    store = SpyStore()
    await store.upsert([chunk_point(folder=HR_FOLDER, text="leave policy days")])

    await search(store, folders=[HR_FOLDER, HR_FOLDER])

    assert store.searches == [[HR_FOLDER]]


async def test_the_in_memory_store_returns_nothing_for_no_folders_or_no_results_wanted() -> None:
    store = await seeded_store(chunk_point(folder=HR_FOLDER, text="leave policy days"))
    vector = KeywordEmbedder()._vector("leave policy days")

    assert await store.search(vector, [], 6, 0.0) == []
    assert await store.search(vector, [HR_FOLDER], 0, 0.0) == []
    assert len(await store.search(vector, [HR_FOLDER], 6, None)) == 1
