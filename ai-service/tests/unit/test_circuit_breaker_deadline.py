"""M6 review L1: a provider call that the CALLER's deadline ends still counts for the breaker.

The small-model steps run inside one caller deadline (`core/structured.py`, `core/rewrite.py`) whose
clock starts before the provider's own timeout, so a model that only hangs used to be cut by the
caller (a cancellation the breaker never saw) and the breaker never opened. Now the request carries
the caller's deadline and the resilient client ends the call itself, a little before it, with an
`LlmTimeoutError` that counts as one retryable failure. A genuine cancellation (the client left) is
still not a failure. Real time is used here (a deadline is a real clock), kept to fractions of a
second; the breaker's cooldown clock is the injected fake one.
"""

import asyncio
from collections.abc import AsyncGenerator

import pytest
from pydantic import BaseModel

from app.adapters.llm.base import LlmEvent, LlmMessage, LlmRequest, LlmTimeoutError, TextDelta
from app.adapters.llm.fake import FakeLlmClient
from app.adapters.llm.resilient import ResilientLlmClient
from app.core.chat_models import HistoryMessage
from app.core.prompt_builder import PromptBuilder
from app.core.rewrite import rewrite_question
from app.core.structured import complete_structured

FAILURES = 3
COOLDOWN = 60.0
DEADLINE = 0.3  # the caller's deadline: shorter than the provider's own timeout (10 s)


class Answer(BaseModel):
    word: str


class Clock:
    def __init__(self) -> None:
        self.now = 1_000.0

    def __call__(self) -> float:
        return self.now


class HangingLlm(FakeLlmClient):
    """A model that accepts the call and never answers."""

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        self.requests.append(request)
        await asyncio.sleep(60)
        yield TextDelta("never")


def ask(task: str = "intent") -> LlmRequest:
    return LlmRequest(
        task=task,  # type: ignore[arg-type]
        messages=(LlmMessage("user", "q"),),
        max_output_tokens=50,
        temperature=0.0,
    )


def client_of(
    primary: FakeLlmClient, clock: Clock, *, provider_timeout: float = 10.0
) -> ResilientLlmClient:
    return ResilientLlmClient(
        primary,
        None,
        breaker_failures=FAILURES,
        breaker_cooldown_seconds=COOLDOWN,
        rewrite_timeout_seconds=provider_timeout,
        clock=clock,
    )


async def structured_call(client: ResilientLlmClient, deadline: float = DEADLINE) -> object:
    result = await complete_structured(
        llm=client, request=ask(), model=Answer, deadline_seconds=deadline
    )
    return result.error


def test_a_request_carries_no_deadline_unless_the_caller_sets_one() -> None:
    assert ask().deadline_at is None


async def test_a_hanging_model_cut_by_the_callers_deadline_opens_the_breaker() -> None:
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock)

    for _ in range(FAILURES):
        assert isinstance(await structured_call(client), LlmTimeoutError)
    assert primary.calls == FAILURES

    for _ in range(3):  # open: skipped at once, the provider is not called again
        await structured_call(client)
    assert primary.calls == FAILURES


async def test_the_rewrite_deadline_counts_for_the_breaker_too() -> None:
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock)
    history = [
        HistoryMessage(role="user", content="hi"),
        HistoryMessage(role="assistant", content="yo"),
    ]

    for _ in range(FAILURES + 2):
        outcome = await rewrite_question(
            llm=client,
            prompts=PromptBuilder(),
            history=history,
            question="and page 5?",
            deadline_seconds=DEADLINE,
            retry_delay_seconds=0,
        )
        assert outcome.rewritten is False  # the user's own words are used

    assert primary.calls == FAILURES


async def test_the_deadline_below_the_provider_timeout_and_above_it_both_count() -> None:
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock, provider_timeout=0.1)  # the provider's own limit is shorter

    for _ in range(FAILURES):
        assert isinstance(await structured_call(client, deadline=5.0), LlmTimeoutError)

    assert primary.calls == FAILURES


async def test_a_half_open_trial_that_hangs_reopens_it_and_only_one_trial_is_made() -> None:
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock)
    for _ in range(FAILURES):
        await structured_call(client)

    clock.now += COOLDOWN
    first = asyncio.create_task(structured_call(client))  # the trial: it hangs
    await asyncio.sleep(0.02)
    await structured_call(client)  # while the trial runs: skipped, the provider is not called
    assert primary.calls == FAILURES + 1
    await first  # the deadline ends the trial: a failure, so the breaker is open again

    await structured_call(client)
    assert primary.calls == FAILURES + 1  # open for another cooldown

    clock.now += COOLDOWN
    await structured_call(client)
    assert primary.calls == FAILURES + 2  # the next trial


async def test_a_genuine_cancellation_is_not_a_failure_and_frees_the_trial() -> None:
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock)

    for _ in range(FAILURES * 2):  # the client leaves while the call is in flight, again and again
        task = asyncio.create_task(client.complete(ask()))
        await asyncio.sleep(0.01)
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task

    assert primary.calls == FAILURES * 2  # still closed: every call reached the provider


async def test_a_call_with_no_deadline_is_bounded_by_the_providers_own_timeout_only() -> None:
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock, provider_timeout=0.1)

    with pytest.raises(LlmTimeoutError):
        await client.complete(ask())  # no caller deadline: the provider's 0.1 s ends it


async def test_a_deadline_so_short_that_both_timers_fall_due_together_still_counts() -> None:
    # When the caller's timer and ours fire in the same event-loop tick the caller's wins and the
    # call is cancelled: a cancellation after our own deadline is counted as the timeout it is.
    clock = Clock()
    primary = HangingLlm()
    client = client_of(primary, clock)

    for _ in range(FAILURES + 2):
        await structured_call(client, deadline=0.02)

    assert primary.calls == FAILURES
