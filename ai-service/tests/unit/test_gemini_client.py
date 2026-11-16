"""The Gemini adapter against a stand-in for the SDK client (no network, no key).

The responses are built from the SDK's own `types`, so the parsing is checked against the real
shapes of the installed `google-genai`; only the transport is replaced.
"""

from collections.abc import AsyncIterator, Sequence
from types import SimpleNamespace
from typing import Any

import pytest
from google.genai import errors, types

from app.adapters.llm import gemini as gemini_module
from app.adapters.llm.base import (
    LlmError,
    LlmMessage,
    LlmRateLimitedError,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTimeoutError,
    LlmUnavailableError,
    TextDelta,
    Usage,
)
from app.adapters.llm.gemini import GeminiClient

SECRET = "SECRET-QUESTION-TEXT"


def piece(
    text: str | None = None,
    *,
    finish: types.FinishReason | None = None,
    usage: tuple[int | None, int | None, int | None] | None = None,
    block: types.BlockedReason | None = None,
) -> types.GenerateContentResponse:
    candidates = None
    if text is not None or finish is not None:
        content = (
            types.Content(role="model", parts=[types.Part(text=text)]) if text is not None else None
        )
        candidates = [types.Candidate(content=content, finish_reason=finish)]
    metadata = None
    if usage is not None:
        metadata = types.GenerateContentResponseUsageMetadata(
            prompt_token_count=usage[0],
            candidates_token_count=usage[1],
            thoughts_token_count=usage[2],
        )
    feedback = types.GenerateContentResponsePromptFeedback(block_reason=block) if block else None
    return types.GenerateContentResponse(
        candidates=candidates, usage_metadata=metadata, prompt_feedback=feedback
    )


class SdkStream:
    """What `generate_content_stream` returns: an async iterator that records being closed."""

    def __init__(self, items: Sequence[object]) -> None:
        self._items = list(items)
        self.closed = False

    def __aiter__(self) -> AsyncIterator[types.GenerateContentResponse]:
        return self._iterate()

    async def _iterate(self) -> AsyncIterator[types.GenerateContentResponse]:
        for item in self._items:
            if isinstance(item, BaseException):
                raise item
            yield item  # type: ignore[misc]

    async def aclose(self) -> None:
        self.closed = True


class StubModels:
    def __init__(self, items: Sequence[object] = (), start_error: BaseException | None = None):
        self.stream = SdkStream(items)
        self.start_error = start_error
        self.calls: list[dict[str, Any]] = []

    async def generate_content_stream(self, **kwargs: Any) -> SdkStream:
        self.calls.append(kwargs)
        if self.start_error is not None:
            raise self.start_error
        return self.stream


def client_with(models: StubModels, **options: Any) -> GeminiClient:
    sdk = SimpleNamespace(aio=SimpleNamespace(models=models, aclose=_noop))
    return GeminiClient(
        api_key="unused", model_main="main-model", model_small="small-model", client=sdk, **options
    )


async def _noop() -> None:
    return None


def request(task: str = "answer", **changes: Any) -> LlmRequest:
    base: dict[str, Any] = {
        "task": task,
        "system": "Be brief.",
        "messages": (
            LlmMessage("user", "first"),
            LlmMessage("assistant", "reply"),
            LlmMessage("user", SECRET),
        ),
        "max_output_tokens": 321,
        "temperature": 0.4,
    }
    return LlmRequest(**{**base, **changes})


async def read_into(client: GeminiClient, seen: list[Any]) -> None:
    async for event in client.stream(request()):
        seen.append(event)


async def events_of(client: GeminiClient, llm_request: LlmRequest | None = None) -> list[Any]:
    return [event async for event in client.stream(llm_request or request())]


async def test_the_request_carries_the_model_roles_system_prompt_and_limits() -> None:
    models = StubModels([piece("ok", usage=(10, 2, None))])

    await events_of(client_with(models))

    [call] = models.calls
    assert call["model"] == "main-model"
    assert [(c.role, c.parts[0].text) for c in call["contents"]] == [
        ("user", "first"),
        ("model", "reply"),  # Gemini calls the assistant "model"
        ("user", SECRET),
    ]
    config = call["config"]
    assert config.system_instruction == "Be brief."
    assert config.max_output_tokens == 321
    assert config.temperature == 0.4
    assert config.thinking_config is None


async def test_the_rewrite_uses_the_small_model_and_the_answer_the_main_model() -> None:
    models = StubModels([piece("ok")])
    client = client_with(models)

    await events_of(client, request("rewrite"))

    assert models.calls[0]["model"] == "small-model"
    assert client.model_for("answer") == "main-model"
    assert client.model_for("rewrite") == "small-model"


async def test_a_thinking_budget_is_passed_only_when_configured() -> None:
    models = StubModels([piece("ok")])

    await events_of(client_with(models, thinking_budget=0))

    assert models.calls[0]["config"].thinking_config.thinking_budget == 0


async def test_text_is_streamed_and_the_usage_includes_thinking_tokens() -> None:
    models = StubModels(
        [piece("Twenty "), piece("days [1].", usage=(111, 5, 20), finish=types.FinishReason.STOP)]
    )

    events = await events_of(client_with(models))

    assert events == [TextDelta("Twenty "), TextDelta("days [1]."), Usage(111, 25, False)]


async def test_hitting_the_output_limit_is_reported_as_truncated() -> None:
    models = StubModels(
        [piece("cut off", finish=types.FinishReason.MAX_TOKENS, usage=(5, 7, None))]
    )

    events = await events_of(client_with(models))

    assert events[-1] == Usage(5, 7, True)


async def test_a_reply_stopped_for_quoting_a_source_is_a_cut_short_answer_not_a_refusal() -> None:
    models = StubModels([piece("As the circular says: ", finish=types.FinishReason.RECITATION)])

    events = await events_of(client_with(models))

    assert events[0] == TextDelta("As the circular says: ")
    assert events[-1] == Usage(None, None, True)


async def test_chunks_without_text_are_skipped() -> None:
    models = StubModels([piece(usage=(4, None, None)), piece("hi")])

    events = await events_of(client_with(models))

    assert events == [TextDelta("hi"), Usage(4, None, False)]


@pytest.mark.parametrize(
    "blocked",
    [
        piece(block=types.BlockedReason.SAFETY),
        piece(block=types.BlockedReason.PROHIBITED_CONTENT),
        piece("partial", finish=types.FinishReason.SAFETY),
        piece(finish=types.FinishReason.BLOCKLIST),
        piece(finish=types.FinishReason.SPII),
    ],
)
async def test_a_blocked_prompt_or_answer_is_a_safety_block(
    blocked: types.GenerateContentResponse,
) -> None:
    with pytest.raises(LlmSafetyBlockedError):
        await events_of(client_with(StubModels([blocked])))


async def test_text_before_a_safety_block_is_delivered_then_the_block_is_raised() -> None:
    models = StubModels([piece("Twenty "), piece(finish=types.FinishReason.SAFETY)])
    seen: list[Any] = []

    with pytest.raises(LlmSafetyBlockedError):
        await read_into(client_with(models), seen)

    assert seen == [TextDelta("Twenty ")]


def api_error(code: int, status: str = "ERR") -> errors.APIError:
    body = {"error": {"code": code, "status": status, "message": f"details: {SECRET}"}}
    return (errors.ClientError if code < 500 else errors.ServerError)(code, body)


@pytest.mark.parametrize(
    ("code", "expected", "retryable"),
    [
        (429, LlmRateLimitedError, True),
        (408, LlmTimeoutError, True),
        (504, LlmTimeoutError, True),
        (500, LlmUnavailableError, True),
        (503, LlmUnavailableError, True),
        (400, LlmUnavailableError, False),
        (401, LlmUnavailableError, False),
        (403, LlmUnavailableError, False),
        (404, LlmUnavailableError, False),
    ],
)
async def test_http_errors_become_typed_errors_with_the_right_retry_flag(
    code: int, expected: type[LlmError], retryable: bool
) -> None:
    models = StubModels(start_error=api_error(code))

    with pytest.raises(expected) as raised:
        await events_of(client_with(models))

    assert raised.value.retryable is retryable
    assert SECRET not in str(raised.value)  # the provider's message may quote the prompt


async def test_an_error_in_the_middle_of_the_stream_is_mapped_the_same_way() -> None:
    models = StubModels([piece("Twenty "), api_error(503)])
    seen: list[Any] = []

    with pytest.raises(LlmUnavailableError):
        await read_into(client_with(models), seen)

    assert seen == [TextDelta("Twenty ")]


async def test_a_transport_timeout_is_a_timeout() -> None:
    class ReadTimeout(Exception):  # noqa: N818 (named like httpx's, which is what is matched)
        pass

    with pytest.raises(LlmTimeoutError):
        await events_of(client_with(StubModels(start_error=ReadTimeout(SECRET))))
    with pytest.raises(LlmTimeoutError):
        await events_of(client_with(StubModels(start_error=TimeoutError())))


async def test_any_other_failure_is_unavailable_without_its_text(
    caplog: pytest.LogCaptureFixture,
) -> None:
    with pytest.raises(LlmUnavailableError) as raised:
        await events_of(client_with(StubModels(start_error=ConnectionError(SECRET))))

    assert SECRET not in str(raised.value)
    assert SECRET not in caplog.text


async def test_the_sdk_stream_is_closed_when_the_consumer_stops_early() -> None:
    models = StubModels([piece("one"), piece("two"), piece("three")])
    stream = client_with(models).stream(request())

    async for _ in stream:
        break
    await stream.aclose()

    assert models.stream.closed is True


async def test_complete_collects_text_and_usage() -> None:
    models = StubModels([piece("A "), piece("B", usage=(3, 2, None))])

    completion = await client_with(models).complete(request("rewrite"))

    assert (completion.text, completion.model) == ("A B", "small-model")
    assert (completion.tokens_in, completion.tokens_out) == (3, 2)


def test_the_real_client_is_built_with_the_key_a_timeout_in_milliseconds_and_one_attempt(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    built: dict[str, Any] = {}

    def recorder(**kwargs: Any) -> object:
        built.update(kwargs)
        return object()

    monkeypatch.setattr(gemini_module.genai, "Client", recorder)

    GeminiClient(api_key="k-123", model_main="m", model_small="s", timeout_seconds=12.5)

    assert built["api_key"] == "k-123"
    options = built["http_options"]
    assert options.timeout == 12_500
    assert options.retry_options.attempts == 1  # retrying is the resilient wrapper's job


async def test_the_client_is_closed_through_the_sdk() -> None:
    closed: list[bool] = []

    async def record() -> None:
        closed.append(True)

    sdk = SimpleNamespace(aio=SimpleNamespace(models=StubModels(), aclose=record))

    await GeminiClient(api_key="x", model_main="m", model_small="s", client=sdk).aclose()

    assert closed == [True]
