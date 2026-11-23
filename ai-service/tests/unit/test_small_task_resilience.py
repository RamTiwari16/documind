"""The small-model steps under a flaky provider (G1, G2): headroom for thinking, truncated replies
and one retry of a transient error inside one overall deadline.

Intent, rewrite and history summary are optional work. A transient error (a 5xx or a 429, never a
timeout and never a safety block) is retried once after a short pause, an unusable JSON reply is
asked for once more, and everything must fit in ONE deadline (the small-model timeout), so the
worst silence before the first event stays at what `Settings.worst_case_first_token_seconds` says.
"""

import asyncio
import json
import time

import pytest
from pydantic import BaseModel

from app.adapters.llm.base import (
    LlmCompletion,
    LlmRateLimitedError,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTimeoutError,
    LlmUnavailableError,
)
from app.adapters.llm.fake import FakeLlmClient, FakeTurn, fail, reply
from app.chat_composition import build_chat_config
from app.config import Settings
from app.core.chat_models import HistoryMessage
from app.core.intent import INTENT_MAX_OUTPUT_TOKENS, classify_intent
from app.core.prompt_builder import PromptBuilder
from app.core.rewrite import REWRITE_MAX_OUTPUT_TOKENS, rewrite_question
from app.core.structured import complete_structured, is_transient
from app.core.summary import SUMMARY_MAX_OUTPUT_TOKENS, refresh_summary
from app.services.chat_orchestrator import ChatConfig
from tests.chat_helpers import (
    answering,
    collect_events,
    hr_and_finance_store,
    intent_json,
    intent_reply,
    make_request,
    orchestrator_for,
    streamed_text,
)
from tests.conftest import TEST_API_KEY

NO_PAUSE = 0.0
PROMPTS = PromptBuilder()


class Answer(BaseModel):
    word: str


def request() -> LlmRequest:
    from app.adapters.llm.base import LlmMessage

    return LlmRequest(
        task="intent", messages=(LlmMessage("user", "q"),), max_output_tokens=50, temperature=0.0
    )


GOOD = json.dumps({"word": "ok"})

TRANSIENT = [LlmUnavailableError(), LlmRateLimitedError()]
NOT_TRANSIENT = [LlmTimeoutError(), LlmSafetyBlockedError(), LlmUnavailableError(retryable=False)]


# ---- G1: headroom and truncation ----------------------------------------------------------------


def test_the_small_tasks_leave_room_for_thinking_tokens() -> None:
    assert INTENT_MAX_OUTPUT_TOKENS >= 1_024
    assert REWRITE_MAX_OUTPUT_TOKENS >= 1_024
    assert SUMMARY_MAX_OUTPUT_TOKENS >= 2_048


async def test_a_completion_knows_when_the_provider_cut_the_reply() -> None:
    llm = FakeLlmClient([FakeTurn(chunks=("abc",), truncated=True), reply("abc")])

    first = await llm.complete(request())
    second = await llm.complete(request())

    assert (first.truncated, second.truncated) == (True, False)


async def test_a_truncated_reply_is_invalid_even_when_it_happens_to_parse() -> None:
    llm = FakeLlmClient([FakeTurn(chunks=(GOOD,), truncated=True), reply(GOOD)])

    result = await complete_structured(
        llm=llm, request=request(), model=Answer, retry_delay_seconds=NO_PAUSE
    )

    assert result.attempts == 2  # it counted as the one retry
    assert result.value == Answer(word="ok")


async def test_two_truncated_replies_give_no_value_after_one_retry() -> None:
    llm = FakeLlmClient([FakeTurn(chunks=(GOOD,), truncated=True)] * 3)

    result = await complete_structured(
        llm=llm, request=request(), model=Answer, retry_delay_seconds=NO_PAUSE
    )

    assert (result.value, result.attempts, llm.calls) == (None, 2, 2)
    assert result.error is None  # the model answered, badly


# ---- G2: one retry of a transient error ---------------------------------------------------------


@pytest.mark.parametrize("error", TRANSIENT)
async def test_a_transient_error_is_retried_once_and_the_second_answer_is_used(
    error: Exception,
) -> None:
    llm = FakeLlmClient([fail(error), reply(GOOD, tokens_in=7, tokens_out=2)])  # type: ignore[arg-type]

    result = await complete_structured(
        llm=llm, request=request(), model=Answer, retry_delay_seconds=NO_PAUSE
    )

    assert result.value == Answer(word="ok")
    assert (llm.calls, result.attempts, result.error) == (2, 2, None)
    assert (result.tokens_in, result.tokens_out) == (7, 2)


@pytest.mark.parametrize("error", TRANSIENT)
async def test_a_transient_error_twice_gives_no_value_and_no_third_call(error: Exception) -> None:
    llm = FakeLlmClient([fail(error), fail(error), reply(GOOD)])  # type: ignore[arg-type]

    result = await complete_structured(
        llm=llm, request=request(), model=Answer, retry_delay_seconds=NO_PAUSE
    )

    assert result.value is None
    assert result.error is not None
    assert llm.calls == 2


@pytest.mark.parametrize("error", NOT_TRANSIENT)
async def test_a_timeout_a_safety_block_or_a_rejected_key_is_not_retried(error: Exception) -> None:
    llm = FakeLlmClient([fail(error), reply(GOOD)])  # type: ignore[arg-type]

    result = await complete_structured(
        llm=llm, request=request(), model=Answer, retry_delay_seconds=NO_PAUSE
    )

    assert (result.value, llm.calls) == (None, 1)
    assert result.error is error


def test_only_a_retryable_error_that_is_not_a_timeout_is_transient() -> None:
    assert all(is_transient(error) for error in TRANSIENT)
    assert not any(is_transient(error) for error in NOT_TRANSIENT)


async def test_the_retry_waits_for_the_pause() -> None:
    llm = FakeLlmClient([fail(LlmUnavailableError()), reply(GOOD)])
    started = time.perf_counter()

    await complete_structured(llm=llm, request=request(), model=Answer, retry_delay_seconds=0.1)

    assert time.perf_counter() - started >= 0.09


async def test_the_pause_before_a_retry_is_about_one_second_by_default() -> None:
    from app.core import structured

    assert structured.TRANSIENT_RETRY_DELAY_SECONDS == 1.0


async def test_an_invalid_reply_then_a_transient_error_then_a_good_reply_is_three_calls() -> None:
    llm = FakeLlmClient([reply("nope"), fail(LlmUnavailableError()), reply(GOOD)])

    result = await complete_structured(
        llm=llm, request=request(), model=Answer, retry_delay_seconds=NO_PAUSE
    )

    assert result.value == Answer(word="ok")
    assert llm.calls == 3  # bounded by the deadline, not by the count


class SlowLlm:
    """An LLM whose every call takes `seconds` (and then answers)."""

    def __init__(self, seconds: float, text: str = GOOD) -> None:
        self.seconds, self.text, self.calls = seconds, text, 0

    def model_for(self, task: object) -> str:
        return "slow"

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        self.calls += 1
        await asyncio.sleep(self.seconds)
        return LlmCompletion(self.text, "slow")


async def test_one_deadline_covers_every_call_of_the_step() -> None:
    llm = SlowLlm(0.3, text="not json")  # every reply is invalid, every call is slow
    started = time.perf_counter()

    result = await complete_structured(
        llm=llm,  # type: ignore[arg-type]
        request=request(),
        model=Answer,
        deadline_seconds=0.45,
        retry_delay_seconds=NO_PAUSE,
    )

    assert time.perf_counter() - started < 0.7  # the second call was cut off at 0.45 s
    assert result.value is None
    assert isinstance(result.error, LlmTimeoutError)
    assert llm.calls == 2


async def test_without_a_deadline_nothing_is_cut_off() -> None:
    result = await complete_structured(
        llm=SlowLlm(0.05),  # type: ignore[arg-type]
        request=request(),
        model=Answer,
        retry_delay_seconds=NO_PAUSE,
    )

    assert result.value == Answer(word="ok")


# ---- the three steps ----------------------------------------------------------------------------


async def test_the_classifier_retries_a_transient_error_once() -> None:
    llm = FakeLlmClient([fail(LlmUnavailableError()), intent_reply("identity")])

    outcome = await classify_intent(
        llm=llm, prompts=PROMPTS, question="Who am I?", retry_delay_seconds=NO_PAUSE
    )

    assert (outcome.intent, outcome.flag, llm.calls) == ("identity", None, 2)


async def test_the_classifier_defaults_after_two_transient_errors() -> None:
    llm = FakeLlmClient([fail(LlmUnavailableError()), fail(LlmRateLimitedError())])

    outcome = await classify_intent(
        llm=llm, prompts=PROMPTS, question="Who am I?", retry_delay_seconds=NO_PAUSE
    )

    assert (outcome.intent, outcome.flag) == ("document_question", "intent_defaulted")
    assert llm.calls == 2


async def test_the_classifier_does_not_retry_a_timeout() -> None:
    llm = FakeLlmClient([fail(LlmTimeoutError()), intent_reply("identity")])

    outcome = await classify_intent(
        llm=llm, prompts=PROMPTS, question="Who am I?", retry_delay_seconds=NO_PAUSE
    )

    assert (outcome.flag, llm.calls) == ("intent_defaulted", 1)


async def test_the_classifier_stops_at_the_deadline() -> None:
    outcome = await classify_intent(
        llm=SlowLlm(5.0),  # type: ignore[arg-type]
        prompts=PROMPTS,
        question="Who am I?",
        deadline_seconds=0.1,
        retry_delay_seconds=NO_PAUSE,
    )

    assert outcome.flag == "intent_defaulted"


HISTORY = [
    HistoryMessage(role="user", content="What is the leave policy?"),
    HistoryMessage(role="assistant", content="Twenty days [1]."),
]


async def test_the_rewrite_retries_a_transient_error_once() -> None:
    llm = FakeLlmClient(
        [fail(LlmUnavailableError()), reply(json.dumps({"question": "Leave policy on page 5?"}))]
    )

    outcome = await rewrite_question(
        llm=llm,
        prompts=PROMPTS,
        history=HISTORY,
        question="and page 5?",
        retry_delay_seconds=NO_PAUSE,
    )

    assert (outcome.question, outcome.rewritten, llm.calls) == ("Leave policy on page 5?", True, 2)


async def test_the_rewrite_does_not_retry_a_timeout_or_an_unusable_reply() -> None:
    timed_out = FakeLlmClient([fail(LlmTimeoutError()), reply("{}")])
    unusable = FakeLlmClient([reply("not json"), reply("{}")])

    for llm in (timed_out, unusable):
        outcome = await rewrite_question(
            llm=llm,
            prompts=PROMPTS,
            history=HISTORY,
            question="and page 5?",
            retry_delay_seconds=NO_PAUSE,
        )
        assert (outcome.question, outcome.rewritten, llm.calls) == ("and page 5?", False, 1)


async def test_the_rewrite_stops_at_the_deadline() -> None:
    outcome = await rewrite_question(
        llm=SlowLlm(5.0),  # type: ignore[arg-type]
        prompts=PROMPTS,
        history=HISTORY,
        question="and page 5?",
        deadline_seconds=0.1,
        retry_delay_seconds=NO_PAUSE,
    )

    assert (outcome.question, outcome.rewritten) == ("and page 5?", False)


async def test_the_summary_retries_a_transient_error_once() -> None:
    llm = FakeLlmClient([fail(LlmUnavailableError()), reply(json.dumps({"summary": "A summary."}))])
    messages = [
        HistoryMessage(role="user" if n % 2 == 0 else "assistant", content=f"message {n}")
        for n in range(14)
    ]

    outcome = await refresh_summary(
        llm=llm,
        prompts=PROMPTS,
        previous=None,
        messages=messages,
        retry_delay_seconds=NO_PAUSE,
    )

    assert (outcome.text, outcome.flag, llm.calls) == ("A summary.", "summary_refreshed", 2)


# ---- end to end and the numbers -----------------------------------------------------------------


async def test_a_transient_classifier_error_is_retried_inside_a_turn() -> None:
    store = await hr_and_finance_store()
    llm = FakeLlmClient([fail(LlmUnavailableError()), intent_reply("identity")])
    config = ChatConfig(score_threshold=0.5, transient_retry_seconds=NO_PAUSE)

    events = await collect_events(
        orchestrator_for(store, llm, config=config, intent_scripted=True),
        make_request("Who am I?"),
    )

    assert [r.task for r in llm.requests] == ["intent", "intent"]
    assert "Asha Rao" in streamed_text(events)


async def test_the_flaky_provider_does_not_default_a_turn_that_the_retry_can_save() -> None:
    store = await hr_and_finance_store()
    llm = FakeLlmClient(
        [
            fail(LlmUnavailableError()),
            reply(intent_json("document_question")),
            answering("Days [1]."),
        ]
    )
    config = ChatConfig(score_threshold=0.5, transient_retry_seconds=NO_PAUSE)

    events = await collect_events(
        orchestrator_for(store, llm, config=config, intent_scripted=True), make_request()
    )

    assert events[-1].guardrail_flags == ()  # type: ignore[union-attr]


def make_settings(**changes: object) -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def test_the_deadline_of_the_small_steps_is_the_existing_small_model_timeout() -> None:
    settings = make_settings(llm_rewrite_timeout_seconds=12.0)

    config = build_chat_config(settings)

    assert config.small_model_seconds == settings.rewrite_timeout_seconds == 12.0
    assert ChatConfig().transient_retry_seconds == 1.0


def test_the_worst_case_silence_did_not_change_with_the_retry() -> None:
    # Classifier and rewrite each keep ONE deadline of `rewrite_timeout_seconds`; the retry and the
    # JSON retry spend time inside it, so the number stays 238 s and under the relay's 240 s limit.
    settings = make_settings(gemini_api_key="k", llm_model_main="m", llm_model_small="s")

    assert settings.worst_case_first_token_seconds <= 240


# ---- N6 (round 2): a retry is only worth it while more than half of the deadline is left --------


class FlakyAfter:
    """The first call waits `seconds` and then fails with a transient error; the second answers."""

    def __init__(self, seconds: float, text: str = GOOD) -> None:
        self.seconds, self.text, self.calls = seconds, text, 0

    def model_for(self, task: object) -> str:
        return "flaky"

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        self.calls += 1
        if self.calls == 1:
            await asyncio.sleep(self.seconds)
            raise LlmUnavailableError()
        return LlmCompletion(self.text, "flaky")


async def test_a_transient_error_late_in_the_deadline_is_not_retried() -> None:
    llm = FlakyAfter(0.3)  # the error comes at 0.3 s of a 0.5 s deadline: less than half is left

    result = await complete_structured(
        llm=llm,  # type: ignore[arg-type]
        request=request(),
        model=Answer,
        deadline_seconds=0.5,
        retry_delay_seconds=NO_PAUSE,
    )

    assert (result.value, llm.calls) == (None, 1)
    assert isinstance(result.error, LlmUnavailableError)


async def test_a_transient_error_early_in_the_deadline_is_retried() -> None:
    llm = FlakyAfter(0.05)  # at 0.05 s of a 1 s deadline

    result = await complete_structured(
        llm=llm,  # type: ignore[arg-type]
        request=request(),
        model=Answer,
        deadline_seconds=1.0,
        retry_delay_seconds=NO_PAUSE,
    )

    assert result.value == Answer(word="ok")
    assert llm.calls == 2


async def test_the_rewrite_does_not_retry_late_in_its_deadline_either() -> None:
    llm = FlakyAfter(0.3, text=json.dumps({"question": "Leave policy on page 5?"}))

    outcome = await rewrite_question(
        llm=llm,  # type: ignore[arg-type]
        prompts=PROMPTS,
        history=HISTORY,
        question="and page 5?",
        deadline_seconds=0.5,
        retry_delay_seconds=NO_PAUSE,
    )

    assert (outcome.question, outcome.rewritten, llm.calls) == ("and page 5?", False, 1)


async def test_without_a_deadline_the_transient_retry_is_always_allowed() -> None:
    llm = FlakyAfter(0.2)

    result = await complete_structured(
        llm=llm,  # type: ignore[arg-type]
        request=request(),
        model=Answer,
        retry_delay_seconds=NO_PAUSE,
    )

    assert result.value == Answer(word="ok")
