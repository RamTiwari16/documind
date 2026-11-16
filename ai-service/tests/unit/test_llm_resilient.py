"""The fallback chain (C8): retry with backoff before the first token, then Ollama, then error."""

import asyncio
from collections.abc import AsyncGenerator

import pytest

from app.adapters.llm.base import (
    LlmCompletion,
    LlmEvent,
    LlmMessage,
    LlmRateLimitedError,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTimeoutError,
    LlmUnavailableError,
    StreamStart,
    TextDelta,
    Usage,
)
from app.adapters.llm.fake import FakeLlmClient, FakeTurn, fail, reply
from app.adapters.llm.resilient import ResilientLlmClient

REQUEST = LlmRequest(task="answer", messages=(LlmMessage("user", "hi"),), max_output_tokens=100)


class FakeClock:
    """Stands in for `asyncio.sleep`: records the delays and returns at once."""

    def __init__(self) -> None:
        self.sleeps: list[float] = []

    async def sleep(self, seconds: float) -> None:
        self.sleeps.append(seconds)


def chain(
    primary: FakeLlmClient | None,
    fallback: FakeLlmClient | None,
    clock: FakeClock,
    **options: float,
) -> ResilientLlmClient:
    return ResilientLlmClient(primary, fallback, sleep=clock.sleep, **options)  # type: ignore[arg-type]


async def read_into(client: ResilientLlmClient, seen: list[LlmEvent]) -> None:
    async for event in client.stream(REQUEST):
        seen.append(event)


async def drain(client: ResilientLlmClient) -> list[LlmEvent]:
    return [event async for event in client.stream(REQUEST)]


def text_of(events: list[LlmEvent]) -> str:
    return "".join(event.text for event in events if isinstance(event, TextDelta))


async def test_a_healthy_primary_answers_without_waiting_or_using_the_fallback() -> None:
    clock = FakeClock()
    primary = FakeLlmClient([reply("Hello ", "world", tokens_in=5, tokens_out=2)], main_model="gem")
    fallback = FakeLlmClient()

    events = await drain(chain(primary, fallback, clock))

    assert events[0] == StreamStart("gem", False)
    assert text_of(events) == "Hello world"
    assert events[-1] == Usage(5, 2, False)
    assert clock.sleeps == []
    assert fallback.calls == 0


async def test_a_429_is_retried_with_exponential_backoff_before_the_first_token() -> None:
    clock = FakeClock()
    primary = FakeLlmClient([fail(LlmRateLimitedError()), fail(LlmRateLimitedError()), reply("ok")])

    events = await drain(chain(primary, None, clock, backoff_base_seconds=1.0))

    assert text_of(events) == "ok"
    assert events[0] == StreamStart("fake-main", False)
    assert primary.calls == 3
    assert clock.sleeps == [1.0, 2.0]


async def test_the_backoff_never_exceeds_its_cap() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmTimeoutError()))

    with pytest.raises(LlmTimeoutError):
        await drain(
            chain(
                primary,
                None,
                clock,
                max_retries=2,
                backoff_base_seconds=5.0,
                backoff_cap_seconds=6.0,
            )
        )

    assert clock.sleeps == [5.0, 6.0]


async def test_after_the_retries_the_fallback_answers_and_is_marked() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()), main_model="gem")
    fallback = FakeLlmClient([reply("local answer")], main_model="llama")

    events = await drain(chain(primary, fallback, clock, backoff_base_seconds=1.0))

    assert events[0] == StreamStart("llama", True)
    assert text_of(events) == "local answer"
    assert primary.calls == 3  # the first attempt and two retries: at most two retries
    assert clock.sleeps == [1.0, 2.0]
    assert fallback.calls == 1


async def test_a_failure_that_cannot_succeed_goes_straight_to_the_fallback() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmUnavailableError(retryable=False)))
    fallback = FakeLlmClient([reply("local")])

    events = await drain(chain(primary, fallback, clock))

    assert text_of(events) == "local"
    assert primary.calls == 1
    assert clock.sleeps == []


async def test_a_5xx_style_failure_is_retried() -> None:
    clock = FakeClock()
    primary = FakeLlmClient([fail(LlmUnavailableError()), reply("recovered")])

    events = await drain(chain(primary, None, clock))

    assert text_of(events) == "recovered"
    assert primary.calls == 2


async def test_a_failure_after_the_first_token_is_not_retried_and_the_fallback_is_not_used() -> (
    None
):
    clock = FakeClock()
    primary = FakeLlmClient([fail(LlmUnavailableError(), after=["Twenty "]), reply("never")])
    fallback = FakeLlmClient([reply("never either")])
    client = chain(primary, fallback, clock)
    seen: list[LlmEvent] = []

    with pytest.raises(LlmUnavailableError):
        await read_into(client, seen)

    assert text_of(seen) == "Twenty "
    assert primary.calls == 1
    assert fallback.calls == 0
    assert clock.sleeps == []


async def test_a_safety_block_is_raised_as_it_is_and_never_retried_or_sent_to_the_fallback() -> (
    None
):
    clock = FakeClock()
    primary = FakeLlmClient([fail(LlmSafetyBlockedError())])
    fallback = FakeLlmClient([reply("would answer anyway")])

    with pytest.raises(LlmSafetyBlockedError):
        await drain(chain(primary, fallback, clock))

    assert primary.calls == 1
    assert fallback.calls == 0
    assert clock.sleeps == []


async def test_with_both_models_down_the_error_is_llm_unavailable() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()))
    fallback = FakeLlmClient(responder=lambda _: fail(LlmUnavailableError()))

    with pytest.raises(LlmUnavailableError):
        await drain(chain(primary, fallback, clock))

    assert primary.calls == 3
    assert fallback.calls == 1


async def test_when_everything_timed_out_the_error_is_a_timeout() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmTimeoutError()))
    fallback = FakeLlmClient(responder=lambda _: fail(LlmTimeoutError()))

    with pytest.raises(LlmTimeoutError):
        await drain(chain(primary, fallback, clock))


async def test_without_any_provider_the_error_is_llm_unavailable() -> None:
    with pytest.raises(LlmUnavailableError):
        await drain(chain(None, None, FakeClock()))


async def test_with_no_retries_configured_the_fallback_follows_the_first_failure() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()))
    fallback = FakeLlmClient([reply("local")])

    events = await drain(chain(primary, fallback, clock, max_retries=0))

    assert text_of(events) == "local"
    assert primary.calls == 1
    assert clock.sleeps == []


class HangingClient(FakeLlmClient):
    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        self.requests.append(request)
        await asyncio.sleep(30)
        yield TextDelta("never")


async def test_a_provider_that_goes_silent_counts_as_a_timeout_and_is_retried() -> None:
    clock = FakeClock()
    primary = HangingClient()
    fallback = FakeLlmClient([reply("local")])

    events = await drain(chain(primary, fallback, clock, primary_timeout_seconds=0.01))

    assert text_of(events) == "local"
    assert primary.calls == 3
    assert clock.sleeps == [1.0, 2.0]


async def test_a_provider_that_breaks_its_contract_costs_one_provider_not_the_turn() -> None:
    clock = FakeClock()

    class Broken(FakeLlmClient):
        async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
            self.requests.append(request)
            raise KeyError("an adapter bug with secret text")
            yield TextDelta("unreachable")

    primary = Broken()
    fallback = FakeLlmClient([reply("local")])

    events = await drain(chain(primary, fallback, clock))

    assert text_of(events) == "local"
    assert primary.calls == 1  # not retried: it will break the same way


async def test_a_stream_with_no_text_still_reports_its_model() -> None:
    clock = FakeClock()
    primary = FakeLlmClient([FakeTurn(tokens_in=3, tokens_out=0)], main_model="gem")

    events = await drain(chain(primary, None, clock))

    assert events == [StreamStart("gem", False), Usage(3, 0, False)]


async def test_empty_text_pieces_are_dropped() -> None:
    primary = FakeLlmClient([reply("", "a", "", "b")])

    events = await drain(chain(primary, None, FakeClock()))

    assert [e.text for e in events if isinstance(e, TextDelta)] == ["a", "b"]


async def test_complete_collects_the_stream_into_one_answer() -> None:
    primary = FakeLlmClient([reply("Hello ", "there", tokens_in=4, tokens_out=2)], main_model="gem")

    completion = await chain(primary, None, FakeClock()).complete(REQUEST)

    assert completion == LlmCompletion("Hello there", "gem", False, 4, 2)


async def test_closing_the_stream_early_closes_the_provider_stream() -> None:
    closed: list[bool] = []

    class Tracking(FakeLlmClient):
        async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
            try:
                yield TextDelta("one")
                yield TextDelta("two")
            finally:
                closed.append(True)

    stream = chain(Tracking(), None, FakeClock()).stream(REQUEST)
    async for event in stream:
        if isinstance(event, TextDelta):
            break
    await stream.aclose()

    assert closed == [True]


def test_the_first_provider_is_the_one_whose_model_is_reported() -> None:
    primary = FakeLlmClient(main_model="gem-main", small_model="gem-small")
    fallback = FakeLlmClient(main_model="llama")

    client = chain(primary, fallback, FakeClock())

    assert client.model_for("answer") == "gem-main"
    assert client.model_for("rewrite") == "gem-small"
    assert chain(None, None, FakeClock()).model_for("answer") == "none"


async def test_a_rewrite_gets_one_quick_attempt_on_the_primary_and_never_the_fallback() -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()))
    fallback = FakeLlmClient([reply("never used")])
    client = chain(primary, fallback, clock, max_retries=2)
    request = LlmRequest(task="rewrite", messages=(LlmMessage("user", "hi"),), max_output_tokens=50)

    with pytest.raises(LlmRateLimitedError):
        [event async for event in client.stream(request)]

    assert primary.calls == 1
    assert fallback.calls == 0
    assert clock.sleeps == []


async def test_a_slow_rewrite_is_cut_off_at_the_rewrite_timeout_not_the_answer_timeout() -> None:
    async def slow(_: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        await asyncio.sleep(5)
        yield TextDelta("late")

    primary = SlowClient(slow)
    client = ResilientLlmClient(
        primary,  # type: ignore[arg-type]
        None,
        primary_timeout_seconds=30.0,
        rewrite_timeout_seconds=0.05,
    )
    request = LlmRequest(task="rewrite", messages=(LlmMessage("user", "hi"),), max_output_tokens=50)

    with pytest.raises(LlmTimeoutError):
        [event async for event in client.stream(request)]


class SlowClient:
    def __init__(self, behaviour: object) -> None:
        self._behaviour = behaviour

    def model_for(self, task: str) -> str:
        return "slow"

    def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        return self._behaviour(request)  # type: ignore[operator, no-any-return]
