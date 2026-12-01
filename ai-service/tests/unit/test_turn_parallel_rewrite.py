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

from app.adapters.llm.base import LlmCompletion, LlmEvent, LlmRequest, TextDelta, Usage, collect
from app.adapters.llm.fake import FakeLlmClient
from app.core.chat_models import DoneEvent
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
        self.rewrite_cancelled = False
        self.rewrite_finished = False
        self.block_rewrite_for_ever = False
        # A real classifier call takes a network round trip, during which the rewrite starts. The
        # fake has no such wait, so it waits for the rewrite explicitly (except for a first
        # question, where no rewrite is meant to start).
        self.intent_waits_for_rewrite = True

    def model_for(self, task: Any) -> str:
        return self.inner.model_for(task)

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        if request.task == "intent":
            self.intent_started.set()
            if self.intent_waits_for_rewrite:
                await asyncio.wait_for(self.rewrite_started.wait(), 3)
            yield TextDelta(intent_json(self.intent, confidence=1.0))
            yield Usage(7, 3)
        elif request.task == "rewrite":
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
        else:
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
