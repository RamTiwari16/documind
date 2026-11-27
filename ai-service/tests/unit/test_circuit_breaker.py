"""M6 P10: the circuit breaker of the resilient client (spec component 17, ADR-020).

One breaker per (provider, model name). N consecutive retryable failures open it for a cooldown;
while it is open the provider is skipped at once (no call, no sleep); after the cooldown exactly one
trial call is let through, and its result closes or re-opens the breaker. A safety block is an
answer: it never counts. The clock and the sleep function are injected, so nothing here waits.
"""

import asyncio
import contextlib
import logging

import pytest

from app.adapters.llm.base import (
    LlmError,
    LlmMessage,
    LlmRateLimitedError,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTask,
    LlmTimeoutError,
    LlmUnavailableError,
    StreamStart,
    TextDelta,
)
from app.adapters.llm.fake import FakeLlmClient, FakeTurn, fail, reply
from app.adapters.llm.resilient import ResilientLlmClient

FAILURES = 3
COOLDOWN = 60.0


def ask(task: LlmTask = "answer") -> LlmRequest:
    return LlmRequest(task=task, messages=(LlmMessage("user", "hi"),), max_output_tokens=100)


class Clock:
    def __init__(self) -> None:
        self.now = 1_000.0
        self.sleeps: list[float] = []

    def __call__(self) -> float:
        return self.now

    def advance(self, seconds: float) -> None:
        self.now += seconds

    async def sleep(self, seconds: float) -> None:
        self.sleeps.append(seconds)


def client_of(
    primary: FakeLlmClient | None,
    fallback: FakeLlmClient | None,
    clock: Clock,
    **options: float,
) -> ResilientLlmClient:
    return ResilientLlmClient(
        primary,
        fallback,
        max_retries=0,
        breaker_failures=FAILURES,
        breaker_cooldown_seconds=COOLDOWN,
        clock=clock,
        sleep=clock.sleep,
        **options,  # type: ignore[arg-type]
    )


async def drain(client: ResilientLlmClient, task: LlmTask = "answer") -> list[object]:
    return [event async for event in client.stream(ask(task))]


async def call_and_swallow(client: ResilientLlmClient, task: LlmTask = "answer") -> None:
    with contextlib.suppress(LlmError):
        await drain(client, task)


def failing(error: LlmError | None = None, *, tasks: set[str] | None = None) -> FakeLlmClient:
    """A provider whose calls fail (only the given tasks, when `tasks` is set)."""

    def respond(request: LlmRequest) -> FakeTurn:
        if tasks is None or request.task in tasks:
            return fail(error or LlmUnavailableError())
        return reply("fine")

    return FakeLlmClient(responder=respond)


async def trip(client: ResilientLlmClient, task: LlmTask = "answer") -> None:
    for _ in range(FAILURES):
        await call_and_swallow(client, task)


# ---- opening ------------------------------------------------------------------------------------


async def test_n_consecutive_retryable_failures_open_the_breaker_and_the_provider_is_skipped() -> (
    None
):
    clock = Clock()
    primary = failing()
    client = client_of(primary, None, clock)

    await trip(client)
    assert primary.calls == FAILURES

    with pytest.raises(LlmUnavailableError):
        await drain(client)

    assert primary.calls == FAILURES  # not called again
    assert clock.sleeps == []  # and nothing waited


@pytest.mark.parametrize("error", [LlmRateLimitedError(), LlmTimeoutError(), LlmUnavailableError()])
async def test_a_429_a_timeout_and_a_5xx_all_count_toward_opening(error: LlmError) -> None:
    clock = Clock()
    primary = failing(error)
    client = client_of(primary, None, clock)

    await trip(client)
    await call_and_swallow(client)

    assert primary.calls == FAILURES


async def test_one_failure_less_than_the_limit_leaves_the_breaker_closed() -> None:
    clock = Clock()
    primary = failing()
    client = client_of(primary, None, clock)

    for _ in range(FAILURES - 1):
        await call_and_swallow(client)
    await call_and_swallow(client)  # the Nth failure: this call is still made

    assert primary.calls == FAILURES


async def test_a_success_resets_the_count_of_consecutive_failures() -> None:
    clock = Clock()
    script = [
        *([fail(LlmUnavailableError())] * (FAILURES - 1)),
        reply("ok"),
        *([fail(LlmUnavailableError())] * (FAILURES - 1)),
        reply("still reachable"),
    ]
    total = len(script)  # the fake consumes its script: count it first
    primary = FakeLlmClient(script)
    client = client_of(primary, None, clock)

    results: list[str] = []
    for _ in range(total):
        try:
            events = await drain(client)
            results.append("".join(e.text for e in events if isinstance(e, TextDelta)))
        except LlmError:
            results.append("failed")

    assert primary.calls == total  # the breaker never opened
    assert results[-1] == "still reachable"


async def test_a_failure_that_is_not_retryable_does_not_count() -> None:
    clock = Clock()
    primary = failing(LlmUnavailableError(retryable=False))
    client = client_of(primary, None, clock)

    for _ in range(FAILURES * 2):
        await call_and_swallow(client)

    assert (
        primary.calls == FAILURES * 2
    )  # a rejected key is not an outage: the breaker stays closed


async def test_a_failure_after_the_first_token_counts_too() -> None:
    clock = Clock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmTimeoutError(), after=["partial"]))
    client = client_of(primary, None, clock)

    await trip(client)
    await call_and_swallow(client)

    assert primary.calls == FAILURES


# ---- safety blocks are answers ------------------------------------------------------------------


async def test_a_safety_block_never_counts_toward_opening() -> None:
    clock = Clock()
    primary = failing(LlmSafetyBlockedError())
    client = client_of(primary, None, clock)

    for _ in range(FAILURES * 3):
        with pytest.raises(LlmSafetyBlockedError):
            await drain(client)

    assert primary.calls == FAILURES * 3


async def test_a_safety_block_does_not_hide_the_failures_around_it_either() -> None:
    clock = Clock()
    script: list[FakeTurn] = [
        fail(LlmUnavailableError()),
        fail(LlmUnavailableError()),
        fail(LlmSafetyBlockedError()),
        fail(LlmUnavailableError()),
        reply("never reached"),
    ]
    primary = FakeLlmClient(script)
    client = client_of(primary, None, clock)

    for _ in range(4):
        await call_and_swallow(client)

    # The safety block was an answer (the provider is up), so it ended the run of failures: the
    # breaker is still closed after four calls and the fifth one is made.
    await call_and_swallow(client)
    assert primary.calls == 5


# ---- while it is open ---------------------------------------------------------------------------


async def test_with_the_primary_open_the_fallback_answers_and_is_marked() -> None:
    clock = Clock()
    primary = failing()
    fallback = FakeLlmClient(responder=lambda _: reply("local answer"), main_model="llama")
    client = client_of(primary, fallback, clock)
    await trip(client)  # each failing call is answered by the fallback

    events = await drain(client)

    assert events[0] == StreamStart("llama", True)
    assert "".join(e.text for e in events if isinstance(e, TextDelta)) == "local answer"
    assert primary.calls == FAILURES  # skipped at once
    assert clock.sleeps == []


async def test_with_every_provider_open_the_error_is_immediate() -> None:
    clock = Clock()
    primary = failing()
    fallback = failing()
    client = client_of(primary, fallback, clock)
    await trip(client)
    calls_before = (primary.calls, fallback.calls)

    with pytest.raises(LlmUnavailableError) as error:
        await drain(client)

    assert (primary.calls, fallback.calls) == calls_before
    assert clock.sleeps == []
    assert error.value.retryable is False  # callers must not retry an open circuit after a pause


async def test_an_open_breaker_does_not_make_a_retrying_attempt_wait() -> None:
    clock = Clock()
    primary = failing()
    client = ResilientLlmClient(
        primary,
        None,
        max_retries=2,
        backoff_base_seconds=1.0,
        breaker_failures=2,
        breaker_cooldown_seconds=COOLDOWN,
        clock=clock,
        sleep=clock.sleep,
    )

    await call_and_swallow(client)

    # attempt 1 fails, a backoff of 1 s, attempt 2 fails and opens the breaker: no third attempt,
    # and no second backoff for an attempt that will not be made.
    assert primary.calls == 2
    assert clock.sleeps == [1.0]


# ---- the cooldown and the trial -----------------------------------------------------------------


async def test_before_the_cooldown_ends_the_breaker_stays_open() -> None:
    clock = Clock()
    primary = failing()
    client = client_of(primary, None, clock)
    await trip(client)

    clock.advance(COOLDOWN - 1)
    await call_and_swallow(client)

    assert primary.calls == FAILURES


async def test_after_the_cooldown_one_trial_call_goes_through_and_a_success_closes_it() -> None:
    clock = Clock()
    primary = FakeLlmClient(
        [*([fail(LlmUnavailableError())] * FAILURES), reply("back"), reply("again")]
    )
    client = client_of(primary, None, clock)
    await trip(client)

    clock.advance(COOLDOWN)
    events = await drain(client)  # the trial
    assert "".join(e.text for e in events if isinstance(e, TextDelta)) == "back"

    again = await drain(client)  # closed: normal calls
    assert "".join(e.text for e in again if isinstance(e, TextDelta)) == "again"
    assert primary.calls == FAILURES + 2


async def test_a_failed_trial_opens_the_breaker_again_for_a_full_cooldown() -> None:
    clock = Clock()
    primary = failing()
    client = client_of(primary, None, clock)
    await trip(client)

    clock.advance(COOLDOWN)
    await call_and_swallow(client)  # the trial fails
    assert primary.calls == FAILURES + 1

    clock.advance(COOLDOWN - 1)
    await call_and_swallow(client)  # still open
    assert primary.calls == FAILURES + 1

    clock.advance(1)
    await call_and_swallow(client)  # the next trial
    assert primary.calls == FAILURES + 2


async def test_only_one_trial_is_let_through_while_it_is_running() -> None:
    clock = Clock()
    release = asyncio.Event()
    entered = asyncio.Event()

    class SlowTrial(FakeLlmClient):
        async def stream(self, request: LlmRequest):  # type: ignore[no-untyped-def,override]
            self.requests.append(request)
            if self.calls <= FAILURES:
                raise LlmUnavailableError()
            entered.set()
            await release.wait()
            yield TextDelta("trial answer")

    primary = SlowTrial()
    fallback = FakeLlmClient(responder=lambda _: reply("local"))
    client = client_of(primary, fallback, clock)
    await trip(client)
    clock.advance(COOLDOWN)

    trial = asyncio.create_task(drain(client))
    await entered.wait()
    concurrent = await drain(client)  # while the trial runs: skipped, answered by the fallback

    assert concurrent[0] == StreamStart("fake-main", True)
    assert primary.calls == FAILURES + 1  # only the trial reached the provider
    release.set()
    await trial


async def test_a_trial_that_ends_in_a_safety_block_closes_the_breaker() -> None:
    clock = Clock()
    primary = FakeLlmClient(
        [*([fail(LlmUnavailableError())] * FAILURES), fail(LlmSafetyBlockedError())]
    )
    primary.responder = lambda _: reply("normal")
    client = client_of(primary, None, clock)
    await trip(client)

    clock.advance(COOLDOWN)
    with pytest.raises(LlmSafetyBlockedError):
        await drain(client)

    events = await drain(client)  # the provider answered (with a block): the circuit is closed
    assert "".join(e.text for e in events if isinstance(e, TextDelta)) == "normal"


async def test_a_trial_the_caller_walks_away_from_does_not_leave_the_breaker_stuck() -> None:
    clock = Clock()
    primary = FakeLlmClient(
        [*([fail(LlmUnavailableError())] * FAILURES), reply("a ", "b ", "c"), reply("next")]
    )
    client = client_of(primary, None, clock)
    await trip(client)
    clock.advance(COOLDOWN)

    stream = client.stream(ask())
    async for event in stream:
        if isinstance(event, TextDelta):
            break  # the client disconnected during the trial
    await stream.aclose()

    events = await drain(client)  # a new trial is allowed, not "a trial is already running"
    assert "".join(e.text for e in events if isinstance(e, TextDelta)) == "next"


# ---- per provider and model ---------------------------------------------------------------------


async def test_the_breaker_is_per_model_because_the_free_quota_is_per_model() -> None:
    clock = Clock()
    primary = failing(tasks={"answer"})  # the main model is dead, the small one works
    client = client_of(primary, None, clock)
    await trip(client, "answer")
    calls_after_trip = primary.calls

    with pytest.raises(LlmUnavailableError):
        await drain(client, "answer")  # main: open, skipped
    assert primary.calls == calls_after_trip

    events = await drain(client, "intent")  # small: its own breaker, still closed
    assert "".join(e.text for e in events if isinstance(e, TextDelta)) == "fine"
    assert primary.calls == calls_after_trip + 1


async def test_two_tasks_on_the_same_model_share_one_breaker() -> None:
    clock = Clock()
    primary = failing(tasks={"answer", "summarize"})  # both use the main model
    client = client_of(primary, None, clock)
    await trip(client, "answer")
    calls_after_trip = primary.calls

    with pytest.raises(LlmUnavailableError):
        await drain(client, "summarize")

    assert primary.calls == calls_after_trip


async def test_the_primary_and_the_fallback_have_separate_breakers() -> None:
    clock = Clock()
    primary = failing()
    fallback = FakeLlmClient(responder=lambda _: reply("local"))  # same model name as the primary
    client = client_of(primary, fallback, clock)

    await trip(client)  # the primary opens; the fallback keeps answering

    events = await drain(client)
    assert events[0] == StreamStart("fake-main", True)
    assert fallback.calls == FAILURES + 1


async def test_the_optional_tasks_feed_their_breaker_and_are_then_skipped_without_waiting() -> None:
    clock = Clock()
    primary = failing(tasks={"intent"})
    client = client_of(primary, FakeLlmClient(responder=lambda _: reply("local")), clock)
    await trip(client, "intent")  # optional work: one attempt, no fallback

    with pytest.raises(LlmUnavailableError) as error:
        await drain(client, "intent")

    assert primary.calls == FAILURES
    assert error.value.retryable is False  # so `core/structured` does not sleep and retry it
    assert clock.sleeps == []


async def test_tool_choice_calls_are_optional_work_with_the_same_breaker_rules() -> None:
    clock = Clock()
    primary = failing(tasks={"tool_choice"})
    client = client_of(primary, None, clock)

    await trip(client, "tool_choice")
    with pytest.raises(LlmUnavailableError):
        await drain(client, "tool_choice")

    assert primary.calls == FAILURES


# ---- the log ------------------------------------------------------------------------------------


async def test_opening_and_closing_are_logged_with_the_provider_and_model_only(
    caplog: pytest.LogCaptureFixture,
) -> None:
    clock = Clock()
    secret = "SECRET-PROMPT-TEXT"
    primary = FakeLlmClient(
        [*([fail(LlmUnavailableError())] * FAILURES), reply("back")], main_model="gem-main"
    )
    client = client_of(primary, None, clock)
    secret_request = LlmRequest(
        task="answer", messages=(LlmMessage("user", secret),), max_output_tokens=10
    )

    with caplog.at_level(logging.INFO, logger="app.adapters.llm.resilient"):
        for _ in range(FAILURES):
            with pytest.raises(LlmUnavailableError):
                [event async for event in client.stream(secret_request)]
        clock.advance(COOLDOWN)
        [event async for event in client.stream(secret_request)]

    messages = [record.getMessage() for record in caplog.records]
    opened = [m for m in messages if "open" in m.lower()]
    closed = [m for m in messages if "clos" in m.lower()]
    assert len(opened) == 1
    assert len(closed) == 1
    for message in (opened[0], closed[0]):
        assert "gem-main" in message
        assert "fake" in message.lower()  # the provider
        assert secret not in message
    assert secret not in " ".join(messages)


# ---- the settings -------------------------------------------------------------------------------


def test_the_breaker_defaults_are_five_failures_and_a_minute() -> None:
    client = ResilientLlmClient(FakeLlmClient(), None)

    assert client.breaker_settings == (5, 60.0)
