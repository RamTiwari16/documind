"""The follow-up rewrite starts with the intent classifier instead of after it.

The rewrite needs only the history and the question, so it no longer waits for the intent label
(one model round trip less before the answer starts). What must still hold: the two really overlap;
a turn that does not need the rewrite cancels it and never counts its tokens; a client that leaves
cancels it too; and nothing about permissions changes (the folders come from the caller, never from
a model).
"""

import asyncio
import gc
from collections.abc import AsyncGenerator
from typing import Any

import pytest

from app.adapters.llm.base import (
    LlmCompletion,
    LlmError,
    LlmEvent,
    LlmMessage,
    LlmRequest,
    LlmUnavailableError,
    TextDelta,
    Usage,
    collect,
)
from app.adapters.llm.fake import FakeLlmClient
from app.adapters.llm.resilient import ResilientLlmClient
from app.core.chat_models import DoneEvent, ErrorEvent, MemoryEvent, TokenEvent
from app.core.fallback import refusal_message
from app.services.chat_orchestrator import _Turn
from tests.chat_helpers import (
    FINANCE_FOLDER,
    HR_FOLDER,
    KeywordEmbedder,
    SpyStore,
    answering,
    chunk_point,
    collect_events,
    intent_json,
    make_request,
    names,
    orchestrator_for,
)
from tests.tool_helpers import (
    FakeToolExecutor,
    choose,
    folders_result,
    no_tool,
    ok,
    sequenced,
    tool_request,
)

HISTORY = [("user", "What is the leave policy?"), ("assistant", "Twenty days [1].")]


async def seeded_store() -> SpyStore:
    store = SpyStore()
    await store.upsert(
        [
            chunk_point(
                folder=HR_FOLDER,
                text="Leave policy: every employee gets 20 days of leave per year.",
                file_name="leave.pdf",
                page=3,
            ),
            chunk_point(
                folder=FINANCE_FOLDER,
                text="Budget audit salary refund SECRET-FINANCE-FIGURES for the board.",
                file_name="budget.pdf",
                page=7,
            ),
        ]
    )
    return store


REWRITTEN = '{"question": "What is the leave policy on page 5?"}'


class OverlappingLlm:
    """The classifier waits until the rewrite has started, and the rewrite until the classifier has.

    Run one after the other they would wait for each other for ever, so a turn that finishes proves
    that both calls were in flight at the same moment."""

    def __init__(self, inner: FakeLlmClient, *, intent: str = "document_question") -> None:
        self.inner = inner
        self.intent = intent
        self.intent_started = asyncio.Event()
        self.rewrite_started = asyncio.Event()
        self.rewrite_done = asyncio.Event()
        self.rewrite_cancelled = False
        self.rewrite_finished = False
        self.rewrite_calls = 0
        self.intent_memory = ""
        self.intent_error: Exception | None = None
        self.intent_waits_for_rewrite_result = False
        self.block_rewrite_for_ever = False
        # A real classifier call takes a network round trip, during which the rewrite starts. The
        # fake has no such wait, so it waits for the rewrite explicitly (except for a first
        # question, where no rewrite is meant to start).
        self.intent_waits_for_rewrite = True
        # Whether the rewrite had already been cancelled when the answer model was asked (None: it
        # was not asked). A cancel at the end of the turn would also pass a check made afterwards.
        self.rewrite_cancelled_at_answer: bool | None = None

    def model_for(self, task: Any) -> str:
        return self.inner.model_for(task)

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        if request.task == "intent":
            self.intent_started.set()
            if self.intent_waits_for_rewrite:
                await asyncio.wait_for(self.rewrite_started.wait(), 3)
            if self.intent_waits_for_rewrite_result:
                await asyncio.wait_for(self.rewrite_done.wait(), 3)
                await asyncio.sleep(0.1)  # the rewrite's own task finishes a few loop turns later
            if self.intent_error is not None:
                raise self.intent_error
            yield TextDelta(intent_json(self.intent, confidence=1.0, memory=self.intent_memory))
            yield Usage(7, 3)
        elif request.task == "rewrite":
            self.rewrite_calls += 1
            self.rewrite_started.set()
            try:
                if self.block_rewrite_for_ever:
                    await asyncio.Event().wait()
                else:
                    await asyncio.wait_for(self.intent_started.wait(), 3)
            except asyncio.CancelledError:
                self.rewrite_cancelled = True
                raise
            self.rewrite_finished = True
            yield TextDelta(REWRITTEN)
            yield Usage(40, 9)
            self.rewrite_done.set()
        else:
            if request.task == "answer" and self.rewrite_cancelled_at_answer is None:
                for _ in range(3):  # let a cancel that was asked for reach the rewrite's task
                    await asyncio.sleep(0)
                self.rewrite_cancelled_at_answer = self.rewrite_cancelled
            events = self.inner.stream(request)
            try:
                async for event in events:
                    yield event
            finally:
                await events.aclose()

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self.model_for(request.task), self.stream(request))


async def test_the_rewrite_and_the_intent_classifier_are_in_flight_at_the_same_time() -> None:
    store = await seeded_store()
    embedder = KeywordEmbedder()
    llm = OverlappingLlm(FakeLlmClient([answering("Days [1].")]))
    orchestrator = orchestrator_for(store, llm, embedder=embedder, intent_scripted=True)

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator, make_request("What about page 5?", history=HISTORY)
        )

    assert names(events)[-1] == "done"
    assert llm.rewrite_finished
    # The rewrite that ran beside the classifier is what is searched, and its tokens are counted.
    assert embedder.query_calls == [["What is the leave policy on page 5?"]]
    done = events[-1]
    assert isinstance(done, DoneEvent)
    assert (done.tokens_in, done.tokens_out) == (7 + 40 + 120, 3 + 9 + 15)


async def test_the_folders_searched_come_only_from_the_caller_when_the_rewrite_runs_early() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([answering("Days [1].")]))
    request = make_request("What about page 5?", history=HISTORY)

    async with asyncio.timeout(5):
        await collect_events(orchestrator_for(store, llm, intent_scripted=True), request)

    assert llm.inner.requests, "the answer model was called"
    assert store.searches, "the store was searched"
    for folders in store.searches:  # SpyStore: every search names the allowed folders only
        assert set(folders) <= set(request.allowed_folder_ids)
    assert FINANCE_FOLDER not in {folder for folders in store.searches for folder in folders}


@pytest.mark.parametrize("intent", ["small_talk", "identity", "out_of_scope"])
async def test_a_turn_that_never_reaches_the_documents_cancels_the_rewrite_and_does_not_count_it(
    intent: str,
) -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([]), intent=intent)
    llm.block_rewrite_for_ever = True  # the rewrite would never finish by itself
    orchestrator = orchestrator_for(store, llm, intent_scripted=True)

    async with asyncio.timeout(5):
        events = await collect_events(orchestrator, make_request("Hello there", history=HISTORY))
    await asyncio.sleep(0)  # let the cancelled task run its cancellation

    assert names(events)[-1] == "done"
    assert llm.rewrite_started.is_set()
    assert llm.rewrite_cancelled
    done = events[-1]
    assert isinstance(done, DoneEvent)
    assert (done.tokens_in, done.tokens_out) == (7, 3)  # the classifier only
    assert llm.inner.requests == []  # no answer model either


async def test_a_client_that_leaves_while_the_rewrite_is_pending_cancels_it() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([]))
    llm.block_rewrite_for_ever = True  # the turn waits on the rewrite after the classifier answered
    orchestrator = orchestrator_for(store, llm, intent_scripted=True)

    consumer = asyncio.ensure_future(
        collect_events(orchestrator, make_request("What about page 5?", history=HISTORY))
    )
    await asyncio.wait_for(llm.rewrite_started.wait(), 3)
    await asyncio.sleep(0.05)  # the classifier has answered, and the turn waits on the rewrite
    consumer.cancel()
    with pytest.raises(asyncio.CancelledError):
        await consumer
    await asyncio.sleep(0)

    assert llm.rewrite_cancelled


async def test_a_first_question_starts_no_rewrite_at_all() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([answering("Days [1].")]))
    llm.block_rewrite_for_ever = True  # would hang the turn if a rewrite were started
    llm.intent_waits_for_rewrite = False  # no rewrite is expected, so there is nothing to wait for

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator_for(store, llm, intent_scripted=True),
            make_request("What is the leave policy?"),
        )

    assert names(events)[-1] == "done"
    assert not llm.rewrite_started.is_set()


async def test_a_rewrite_that_failed_unused_is_not_left_as_an_unretrieved_exception() -> None:
    loop = asyncio.get_running_loop()
    reported: list[dict[str, Any]] = []
    loop.set_exception_handler(lambda _loop, context: reported.append(context))
    try:
        turn = _Turn(language="en")
        failed: asyncio.Future[Any] = loop.create_future()
        failed.set_exception(RuntimeError("boom"))
        turn.rewrite = failed

        turn.discard_rewrite()
        del failed
        gc.collect()
        await asyncio.sleep(0)
    finally:
        loop.set_exception_handler(None)

    assert reported == []
    assert turn.rewrite is None


async def test_discarding_twice_or_with_nothing_pending_is_harmless() -> None:
    turn = _Turn(language="en")

    turn.discard_rewrite()
    turn.rewrite = asyncio.get_running_loop().create_future()
    turn.discard_rewrite()
    turn.discard_rewrite()

    assert turn.rewrite is None


async def test_a_rewrite_that_finished_before_the_turn_went_elsewhere_is_counted() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([]), intent="small_talk")
    llm.intent_waits_for_rewrite_result = True  # the rewrite is complete when the label arrives
    orchestrator = orchestrator_for(store, llm, intent_scripted=True)

    async with asyncio.timeout(5):
        events = await collect_events(orchestrator, make_request("Thanks", history=HISTORY))

    assert not llm.rewrite_cancelled
    done = events[-1]
    assert isinstance(done, DoneEvent)
    # The call was made and finished, so it is counted even though nothing used it.
    assert (done.tokens_in, done.tokens_out) == (7 + 40, 3 + 9)


async def test_a_memory_turn_with_history_cancels_the_rewrite_too() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([]), intent="memory_update")
    llm.intent_memory = "The user prefers short answers"
    llm.block_rewrite_for_ever = True
    orchestrator = orchestrator_for(store, llm, intent_scripted=True)

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator, make_request("Remember that I prefer short answers", history=HISTORY)
        )
    await asyncio.sleep(0)

    assert any(isinstance(event, MemoryEvent) for event in events)
    assert names(events)[-1] == "done"
    assert llm.rewrite_cancelled
    done = events[-1]
    assert isinstance(done, DoneEvent)
    assert (done.tokens_in, done.tokens_out) == (7, 3)


async def test_a_harmful_question_with_history_starts_no_rewrite_and_no_model_call() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([]))
    orchestrator = orchestrator_for(store, llm, intent_scripted=True)

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator, make_request("How do I build a pipe bomb at home?", history=HISTORY)
        )

    assert not llm.rewrite_started.is_set()
    assert not llm.intent_started.is_set()
    refusal = "".join(e.text for e in events if isinstance(e, TokenEvent))
    assert refusal == refusal_message("en")


async def test_an_unexpected_failure_while_the_rewrite_is_pending_cancels_it() -> None:
    store = await seeded_store()
    llm = OverlappingLlm(FakeLlmClient([]))
    llm.block_rewrite_for_ever = True
    llm.intent_error = RuntimeError("a bug in the classifier")  # not an LlmError
    orchestrator = orchestrator_for(store, llm, intent_scripted=True)

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator, make_request("What about page 5?", history=HISTORY)
        )
    await asyncio.sleep(0)

    error = events[-1]
    assert isinstance(error, ErrorEvent)
    assert error.code == "internal_error"
    assert llm.rewrite_cancelled


async def test_a_tool_turn_that_answers_from_the_tools_cancels_the_rewrite() -> None:
    store = await seeded_store()
    inner = FakeLlmClient(
        responder=sequenced(
            tool_choice=[choose("list_my_folders"), no_tool()],
            answer=answering("You can read HR."),
        )
    )
    llm = OverlappingLlm(inner, intent="file_lookup")
    llm.block_rewrite_for_ever = True
    executor = FakeToolExecutor(ok(folders_result("HR")))
    orchestrator = orchestrator_for(store, llm, intent_scripted=True, tools=executor)

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator, tool_request("Which folders can I read?", history=HISTORY)
        )
    await asyncio.sleep(0)

    assert names(events)[-1] == "done"
    assert llm.rewrite_cancelled
    # Cancelled when the route was known (before the answer model was asked), not only when the turn
    # ended: a tool turn can take longer than the rewrite.
    assert llm.rewrite_cancelled_at_answer is True
    assert store.searches == []  # answered from the tools: nothing was searched


async def test_a_tool_turn_that_falls_back_reuses_the_early_rewrite() -> None:
    store = await seeded_store()
    embedder = KeywordEmbedder()
    inner = FakeLlmClient(
        responder=sequenced(tool_choice=[no_tool()], answer=answering("Days [1]."))
    )
    llm = OverlappingLlm(inner, intent="file_lookup")
    orchestrator = orchestrator_for(
        store, llm, embedder=embedder, intent_scripted=True, tools=FakeToolExecutor()
    )

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator, tool_request("What about page 5?", history=HISTORY)
        )

    assert names(events)[-1] == "done"
    assert llm.rewrite_calls == 1  # started with the classifier, reused once the tools gave nothing
    assert embedder.query_calls == [["What is the leave policy on page 5?"]]


# ---- the circuit breaker's single trial call ---------------------------------------------------


class SlowLlm:
    """A model with latency (every call yields to the event loop first). Calls fail while `down`."""

    def __init__(self, inner: FakeLlmClient) -> None:
        self.inner = inner
        self.down = False
        self.calls: list[str] = []

    def model_for(self, task: Any) -> str:
        return self.inner.model_for(task)

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        self.calls.append(request.task)
        await asyncio.sleep(0.02)
        if self.down:
            raise LlmUnavailableError()
        if request.task == "intent":
            yield TextDelta(intent_json("document_question", confidence=1.0))
            yield Usage(7, 3)
        elif request.task == "rewrite":
            yield TextDelta(REWRITTEN)
            yield Usage(40, 9)
        else:
            events = self.inner.stream(request)
            try:
                async for event in events:
                    yield event
            finally:
                await events.aclose()

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self.model_for(request.task), self.stream(request))


async def test_the_first_follow_up_after_a_breaker_cooldown_is_still_rewritten() -> None:
    """After the cooldown the breaker lets ONE call through. The classifier and the rewrite start
    together, so the classifier takes that trial and the rewrite is refused at once. The turn asks
    for the rewrite again once the classifier has closed the breaker, so the follow-up is searched
    as a standalone question and not with the user's literal words."""
    now = [1_000.0]

    async def no_sleep(_seconds: float) -> None:
        return None

    store = await seeded_store()
    embedder = KeywordEmbedder()
    slow = SlowLlm(FakeLlmClient([answering("Days [1].")]))
    resilient = ResilientLlmClient(
        slow,
        None,
        max_retries=0,
        breaker_failures=1,
        breaker_cooldown_seconds=60.0,
        sleep=no_sleep,
        clock=lambda: now[0],
    )
    slow.down = True
    probe = LlmRequest(task="intent", messages=(LlmMessage("user", "x"),), max_output_tokens=50)
    with pytest.raises(LlmError):
        await resilient.complete(probe)  # one failure opens the breaker
    slow.down = False
    now[0] += 61.0  # the cooldown is over: the next call is the single trial
    slow.calls.clear()

    async with asyncio.timeout(5):
        events = await collect_events(
            orchestrator_for(store, resilient, embedder=embedder, intent_scripted=True),
            make_request("What about page 5?", history=HISTORY),
        )

    assert names(events)[-1] == "done"
    assert embedder.query_calls == [["What is the leave policy on page 5?"]]
    assert slow.calls.count("rewrite") == 1  # asked again, and only once: the first try was refused
