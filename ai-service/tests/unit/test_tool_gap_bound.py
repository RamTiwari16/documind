"""M6 P8: the quiet time between two events stays bounded (the .NET relay times out on silence
BETWEEN events, and a `tool` event is sent at every step of the loop).

A virtual clock stands in for time: every model call, tool call and embedding advances it by the
longest the configuration allows, and the clock is read at each event. No real waiting. The
longest gap is then compared with `Settings.worst_case_first_token_seconds`, which must account for
the loop.
"""

from collections.abc import AsyncGenerator, Sequence
from dataclasses import dataclass, field
from itertools import pairwise
from typing import Any

import pytest

from app.adapters.llm.base import LlmCompletion, LlmEvent, LlmRequest, LlmTask
from app.adapters.llm.fake import FakeLlmClient
from app.adapters.tools.base import ToolOutcome
from app.config import Settings
from app.core.chat_models import ChatEvent, ChatRequest
from app.services.chat_orchestrator import ChatConfig, ChatOrchestrator
from tests.chat_helpers import (
    HR_FOLDER,
    LEAVE_TEXT,
    KeywordEmbedder,
    SpyStore,
    answering,
    chunk_point,
    hr_and_finance_store,
    intent_reply,
    orchestrator_for,
    rewrite_reply,
)
from tests.conftest import TEST_API_KEY
from tests.tool_helpers import (
    ALL_TOOLS,
    DOC_ID,
    DOC_UUID,
    FakeToolExecutor,
    choose,
    folders_result,
    no_tool,
    ok,
    search_result,
    sequenced,
    summarize_result,
    tool_request,
)

SMALL = 10.0  # LLM_REWRITE_TIMEOUT_SECONDS: the classifier, the tool choice, the rewrite
TOOL = 10.0  # TOOL_TIMEOUT_SECONDS
SEARCH = 5.0  # embedding the question and one vector search
ANSWER = 3 * 30 + (1 + 2) + 120  # Gemini: three tries and their backoff, then Ollama


def settings_with_tools() -> Settings:
    return Settings(
        _env_file=None,
        internal_api_key=TEST_API_KEY,
        gemini_api_key="g" * 20,  # type: ignore[arg-type]
        llm_model_main="main",
        llm_model_small="small",
        ollama_model="llama",
        tools_base_url="http://api:8080",
    )


@dataclass(slots=True)
class VirtualClock:
    now: float = 0.0


class TimedLlm:
    """Every call takes the longest it may: a small-model task its deadline, an answer its worst."""

    def __init__(self, inner: FakeLlmClient, clock: VirtualClock) -> None:
        self.inner = inner
        self.clock = clock

    def model_for(self, task: LlmTask) -> str:
        return self.inner.model_for(task)

    def _cost(self, request: LlmRequest) -> float:
        return float(ANSWER) if request.task in ("answer", "summarize") else SMALL

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        self.clock.now += self._cost(request)
        async for event in self.inner.stream(request):
            yield event

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        self.clock.now += self._cost(request)
        return await self.inner.complete(request)


class TimedEmbedder(KeywordEmbedder):
    def __init__(self, clock: VirtualClock) -> None:
        super().__init__()
        self._clock = clock

    async def embed_queries(self, texts: Sequence[str]) -> list[list[float]]:
        self._clock.now += SEARCH
        return await super().embed_queries(texts)


class TimedExecutor(FakeToolExecutor):
    def __init__(self, clock: VirtualClock, *outcomes: ToolOutcome | Exception) -> None:
        super().__init__(*outcomes)
        self._clock = clock

    async def execute(self, **kwargs: Any) -> ToolOutcome:
        self._clock.now += TOOL
        return await super().execute(**kwargs)


@dataclass(slots=True)
class Timeline:
    times: list[float] = field(default_factory=list)
    total: float = 0.0

    @property
    def longest_gap(self) -> float:
        marks = [0.0, *self.times]
        return max(later - earlier for earlier, later in pairwise(marks))


async def timeline_of(
    llm: FakeLlmClient,
    executor_outcomes: Sequence[ToolOutcome | Exception],
    request: ChatRequest,
    store: SpyStore | None = None,
) -> Timeline:
    clock = VirtualClock()
    store = store or await hr_and_finance_store()
    orchestrator: ChatOrchestrator = orchestrator_for(
        store,
        TimedLlm(llm, clock),
        embedder=TimedEmbedder(clock),
        config=ChatConfig(
            score_threshold=0.5, small_model_seconds=SMALL, transient_retry_seconds=0
        ),
        intent_scripted=True,
        tools=TimedExecutor(clock, *executor_outcomes),
    )
    timeline = Timeline()
    events: list[ChatEvent] = []
    async for event in orchestrator.run(request):
        timeline.times.append(clock.now)
        events.append(event)
    timeline.total = clock.now
    assert events[-1].name in ("done", "error")
    return timeline


FOLLOW_UP = [("user", "Hello"), ("assistant", "Hi, ask me about your documents.")]


async def test_the_silent_stretch_of_a_first_choice_that_ends_in_no_tool_is_the_worst_case() -> (
    None
):
    # intent, tool choice ("answer"), rewrite, embedding, then the answer: no event until `meta`.
    llm = FakeLlmClient(
        responder=sequenced(
            intent=intent_reply("file_lookup"),
            tool_choice=[no_tool()],
            rewrite=rewrite_reply("Which file has the leave policy?"),
            answer=answering("leave.pdf [1]."),
        )
    )

    timeline = await timeline_of(
        llm, [], tool_request("Which file has the leave policy?", history=FOLLOW_UP)
    )

    bound = settings_with_tools().worst_case_first_token_seconds
    assert timeline.longest_gap == bound == SMALL * 3 + SEARCH + ANSWER


async def test_a_three_step_loop_stays_under_the_bound_although_the_whole_turn_is_longer() -> None:
    executor_outcomes = [ok(search_result("a.pdf"))] * 3
    llm = FakeLlmClient(
        responder=sequenced(
            intent=intent_reply("file_lookup"),
            tool_choice=[choose("search_files", nameQuery=f"q{n}") for n in range(3)],
            answer=answering("Found."),
        )
    )

    timeline = await timeline_of(llm, executor_outcomes, tool_request())

    bound = settings_with_tools().worst_case_first_token_seconds
    assert timeline.longest_gap <= bound
    assert timeline.total > bound  # the events are what keep the relay from timing out
    # the quiet stretches before the answer are the ones that matter: the model call that starts it
    assert timeline.longest_gap == ANSWER


async def test_a_first_call_that_fails_then_the_m5_path_is_within_the_bound() -> None:
    llm = FakeLlmClient(
        responder=sequenced(
            intent=intent_reply("file_lookup"),
            tool_choice=[choose("list_my_folders")],
            rewrite=rewrite_reply("Which file has the leave policy?"),
            answer=answering("leave.pdf [1]."),
        )
    )

    timeline = await timeline_of(
        llm,
        [ToolOutcome("error")],
        tool_request("Which file has the leave policy?", history=FOLLOW_UP),
    )

    assert timeline.longest_gap <= settings_with_tools().worst_case_first_token_seconds


async def test_a_summarised_document_is_within_the_bound() -> None:
    store = SpyStore()
    await store.upsert(
        [chunk_point(folder=HR_FOLDER, text=LEAVE_TEXT, file_name="leave.pdf", document=DOC_UUID)]
    )
    llm = FakeLlmClient(
        responder=sequenced(
            intent=intent_reply("document_summary"),
            tool_choice=[
                choose("search_files", nameQuery="leave"),
                choose("summarize_document", documentId=DOC_ID),
            ],
            summarize=answering("Twenty days [1]."),
        )
    )

    timeline = await timeline_of(
        llm,
        [ok(search_result("leave.pdf")), ok(summarize_result())],
        tool_request("Summarise the leave policy", allowed_tools=ALL_TOOLS),
        store,
    )

    assert timeline.longest_gap <= settings_with_tools().worst_case_first_token_seconds


@pytest.mark.parametrize("limit", [1, 2, 3])
async def test_the_longest_gap_does_not_grow_with_the_number_of_iterations(limit: int) -> None:
    llm = FakeLlmClient(
        responder=sequenced(
            intent=intent_reply("file_lookup"),
            tool_choice=[choose("list_my_folders") for _ in range(limit + 1)],
            answer=answering("Folders."),
        )
    )
    clock = VirtualClock()
    orchestrator = orchestrator_for(
        await hr_and_finance_store(),
        TimedLlm(llm, clock),
        embedder=TimedEmbedder(clock),
        config=ChatConfig(
            score_threshold=0.5,
            small_model_seconds=SMALL,
            transient_retry_seconds=0,
            tool_max_iterations=limit,
        ),
        intent_scripted=True,
        tools=TimedExecutor(clock, *[ok(folders_result("HR"))] * limit),
    )
    marks = [0.0]
    async for _ in orchestrator.run(tool_request()):
        marks.append(clock.now)

    gaps = [later - earlier for earlier, later in pairwise(marks)]
    assert max(gaps) == ANSWER
    assert max(gaps) <= settings_with_tools().worst_case_first_token_seconds
