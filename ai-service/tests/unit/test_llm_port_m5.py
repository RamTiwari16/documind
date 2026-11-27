"""The LLM port in M5: three more tasks and the response schema (plan decisions 7 and 12).

The classifier, the rewrite and the history summary ask for JSON (`response_schema`); the small
model serves rewrite, intent and history_summary, the main model serves answer and summarize. The
resilient client treats the three small-model tasks as optional work: one quick attempt on the
primary model, no retries, no local fallback. (How Gemini and Ollama send the schema is tested
with the adapters.)
"""

import typing

import pytest

from app.adapters.llm.base import (
    LlmMessage,
    LlmRateLimitedError,
    LlmRequest,
    LlmTask,
    LlmTimeoutError,
)
from app.adapters.llm.fake import FakeLlmClient, fail, reply
from app.adapters.llm.resilient import ResilientLlmClient

SMALL_MODEL_TASKS = ("rewrite", "intent", "history_summary")
MAIN_MODEL_TASKS = ("answer", "summarize")


def request(task: str, **options: object) -> LlmRequest:
    return LlmRequest(
        task=task,  # type: ignore[arg-type]
        messages=(LlmMessage("user", "hi"),),
        max_output_tokens=50,
        **options,  # type: ignore[arg-type]
    )


def test_the_task_names_are_the_six_of_the_plan() -> None:
    # M6 added `tool_choice` (docs/plan/M6.md, routing table).
    assert set(typing.get_args(LlmTask)) == {
        "answer",
        "summarize",
        "rewrite",
        "intent",
        "history_summary",
        "tool_choice",
    }


def test_a_request_has_no_response_schema_unless_it_asks_for_one() -> None:
    assert request("answer").response_schema is None


def test_a_request_can_carry_a_response_schema() -> None:
    schema = {"type": "object", "properties": {"question": {"type": "string"}}}

    assert request("rewrite", response_schema=schema).response_schema == schema


@pytest.mark.parametrize("task", SMALL_MODEL_TASKS)
def test_the_fake_serves_the_small_tasks_with_the_small_model(task: str) -> None:
    assert FakeLlmClient().model_for(task) == "fake-small"  # type: ignore[arg-type]


@pytest.mark.parametrize("task", MAIN_MODEL_TASKS)
def test_the_fake_serves_answer_and_summarize_with_the_main_model(task: str) -> None:
    assert FakeLlmClient().model_for(task) == "fake-main"  # type: ignore[arg-type]


async def test_the_fake_records_the_schema_a_request_carried() -> None:
    llm = FakeLlmClient([reply("{}")])
    schema = {"type": "object", "properties": {"intent": {"type": "string"}}}

    await llm.complete(request("intent", response_schema=schema))

    assert llm.requests[0].response_schema == schema


@pytest.mark.parametrize("task", ["intent", "history_summary"])
async def test_an_intent_or_summary_call_gets_one_quick_attempt_on_the_primary_only(
    task: str,
) -> None:
    sleeps: list[float] = []

    async def no_sleep(seconds: float) -> None:
        sleeps.append(seconds)

    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()))
    fallback = FakeLlmClient([reply("never used")])
    client = ResilientLlmClient(primary, fallback, max_retries=2, sleep=no_sleep)  # type: ignore[arg-type]

    with pytest.raises(LlmRateLimitedError):
        [event async for event in client.stream(request(task))]

    assert primary.calls == 1
    assert fallback.calls == 0
    assert sleeps == []


@pytest.mark.parametrize("task", ["intent", "history_summary"])
async def test_a_slow_intent_or_summary_call_is_cut_off_at_the_short_timeout(task: str) -> None:
    import asyncio

    class Slow:
        def model_for(self, task: str) -> str:
            return "slow"

        async def stream(self, request: LlmRequest):  # type: ignore[no-untyped-def]
            await asyncio.sleep(5)
            yield None

    client = ResilientLlmClient(
        Slow(),  # type: ignore[arg-type]
        None,
        primary_timeout_seconds=30.0,
        rewrite_timeout_seconds=0.05,
    )

    with pytest.raises(LlmTimeoutError):
        [event async for event in client.stream(request(task))]


async def test_an_answer_is_still_retried_as_before() -> None:
    sleeps: list[float] = []

    async def no_sleep(seconds: float) -> None:
        sleeps.append(seconds)

    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()))
    fallback = FakeLlmClient([reply("from the fallback")])
    client = ResilientLlmClient(primary, fallback, max_retries=2, sleep=no_sleep)  # type: ignore[arg-type]

    events = [event async for event in client.stream(request("answer"))]

    assert primary.calls == 3
    assert fallback.calls == 1
    assert events
