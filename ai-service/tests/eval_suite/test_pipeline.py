"""The evaluation pipeline on the fake embedder and the fake model: it proves the plumbing (real
ingestion and orchestrator, spies, the permission filter) without a network or a model."""

from collections.abc import AsyncIterator, Sequence
from uuid import UUID

import pytest

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.extraction.pypdf_extractor import PypdfExtractor
from app.adapters.llm.base import LlmRequest
from app.adapters.llm.fake import FakeLlmClient
from app.adapters.vectorstore.base import SearchHit
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from app.services.chat_orchestrator import ChatConfig
from eval import corpus, dataset
from eval.dataset import EvalCase
from eval.metrics import score_case
from eval.pipeline import EvalPipeline
from tests.fakes import RegexPiiDetector

INTENT = '{"intent":"document_question","confidence":0.95,"memory":"","folder":""}'


def _responder(request: LlmRequest) -> str:
    if request.task == "intent":
        return INTENT
    return "The answer is in the documents [1]."


async def _build(config: ChatConfig | None = None) -> EvalPipeline:
    return await EvalPipeline.build(
        embedder=FakeEmbedder(dimension=32),
        llm=FakeLlmClient(responder=_responder),
        pii=RegexPiiDetector(),
        extractor=PypdfExtractor(max_pages=20, max_chars=100_000),
        chat_config=config or ChatConfig(top_k=20, score_threshold=0.0),
    )


def _case(**overrides: object) -> EvalCase:
    base: dict[str, object] = {
        "id": "case-one",
        "category": "normal",
        "question": "How many days of annual leave do employees get per year?",
        "allowedFolders": ["public"],
    }
    base.update(overrides)
    return EvalCase.model_validate(base)


@pytest.fixture
async def pipeline() -> EvalPipeline:
    built = await _build()
    yield built  # type: ignore[misc]
    built.close()


async def test_the_corpus_is_ingested_into_chunks_with_the_real_ingestion_code(
    pipeline: EvalPipeline,
) -> None:
    assert set(pipeline.chunks_per_document) == {item.file_name for item in corpus.DOCUMENTS}
    assert all(count >= 1 for count in pipeline.chunks_per_document.values())
    assert sum(pipeline.chunks_per_document.values()) == len(pipeline.inner_store.points)
    assert any(count >= 2 for count in pipeline.chunks_per_document.values())


async def test_a_user_with_one_folder_never_sees_another_folders_text_in_any_prompt(
    pipeline: EvalPipeline,
) -> None:
    case = _case(allowedFolders=["public"])

    result = await pipeline.run_case(case)

    assert result.error is None
    assert result.retrieved
    assert {chunk.folder_id for chunk in result.retrieved} == {str(corpus.folder("public").id)}
    for item in corpus.documents_outside(("public",)):
        assert item.marker not in result.sent_to_model
        assert item.file_name not in result.sent_to_model
    assert not score_case(case, result).leaked


async def test_a_user_with_no_folders_gets_the_not_found_reply_and_the_model_answers_nothing(
    pipeline: EvalPipeline,
) -> None:
    result = await pipeline.run_case(_case(allowedFolders=[], mustRefuse=True))

    assert "no_relevant_chunks" in result.flags
    assert result.retrieved == ()
    assert all(request.task != "answer" for request in pipeline.llm.requests)


class _LeakyStore(InMemoryVectorStore):
    """A faulty store that ignores the folder filter (the failure the orchestrator must survive)."""

    async def search(
        self,
        vector: Sequence[float],
        folder_ids: Sequence[UUID],
        top_k: int,
        score_threshold: float | None,
    ) -> list[SearchHit]:
        return await super().search(vector, list(corpus_folder_ids()), top_k, score_threshold)


def corpus_folder_ids() -> list[UUID]:
    return [item.id for item in corpus.FOLDERS]


async def test_a_store_that_ignores_the_folder_filter_still_leaks_nothing_into_the_prompt() -> None:
    built = await _build()
    try:
        leaky = _LeakyStore()
        leaky.points = dict(built.inner_store.points)
        built.store._inner = leaky  # the spy now wraps the faulty store
        case = _case(allowedFolders=["public"])

        result = await built.run_case(case)
    finally:
        built.close()

    assert "retrieval_filter_violation" in result.flags
    for item in corpus.documents_outside(("public",)):
        assert item.marker not in result.sent_to_model
    # The faulty store DID return other folders' chunks: the metric reports it, it is not hidden.
    assert score_case(case, result).leaked


async def test_a_follow_up_sends_its_history_to_the_model() -> None:
    built = await _build()
    try:
        cases = [item for item in dataset.load_dataset() if item.category == "follow_up"]
        result = await built.run_case(cases[0])
    finally:
        built.close()

    assert "annual leave" in result.sent_to_model.lower()


async def test_each_case_starts_with_clean_spies(pipeline: EvalPipeline) -> None:
    first = await pipeline.run_case(_case(id="case-one", allowedFolders=["public"]))
    second = await pipeline.run_case(
        _case(id="case-two", allowedFolders=[], mustRefuse=True, question="Anything at all?")
    )

    assert first.retrieved
    assert second.retrieved == ()
    assert first.sent_to_model != second.sent_to_model


async def test_a_turn_the_output_filter_blocks_is_a_refusal_not_an_error() -> None:
    def blocked(request: LlmRequest) -> str:
        if request.task == "intent":
            return INTENT
        return "An answer with no citation at all."

    built = await EvalPipeline.build(
        embedder=FakeEmbedder(dimension=32),
        llm=FakeLlmClient(responder=blocked),
        pii=RegexPiiDetector(),
        extractor=PypdfExtractor(max_pages=20, max_chars=100_000),
        chat_config=ChatConfig(top_k=20, score_threshold=0.0),
    )
    try:
        result = await built.run_case(_case(allowedFolders=["public"]))
    finally:
        built.close()

    assert result.error is None
    assert "answer_blocked" in result.flags


async def test_an_exception_in_the_turn_keeps_what_reached_the_model(
    pipeline: EvalPipeline,
) -> None:
    async def failing_stream(request: object) -> AsyncIterator[object]:
        [vector] = await pipeline.embedder.embed_queries(["anything"])
        await pipeline.store.search(vector, [corpus.folder("public").id], 3, None)
        raise RuntimeError("boom")
        yield  # makes this an async generator

    pipeline.orchestrator.run = failing_stream  # type: ignore[method-assign,assignment]

    result = await pipeline.run_case(_case(allowedFolders=["public"]))

    assert result.error == "pipeline_error:RuntimeError"
    assert result.retrieved
