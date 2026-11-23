"""M5 P7 at the adapter level: the JSON schema travels with the request (spec component 12).

`LlmRequest.response_schema` is sent to Gemini as `response_mime_type="application/json"` plus
`response_json_schema`, and to Ollama as `format`; the resilient wrapper treats the three
small-model tasks (rewrite, intent, history_summary) as optional work. The SDK and the HTTP layer
are replaced, so there is no network and no key. The port itself (the task names, the field, the
fake's routing and schema recording, the one-attempt rule) is in `test_llm_port_m5.py`; this
file adds the adapters and the cases that file does not have.
"""

import asyncio
import json
from collections.abc import AsyncGenerator, AsyncIterator, Sequence
from types import SimpleNamespace
from typing import Any

import pytest
import respx
from google.genai import types

from app.adapters.llm.base import (
    LlmEvent,
    LlmMessage,
    LlmRateLimitedError,
    LlmRequest,
    LlmTimeoutError,
    LlmUnavailableError,
    StreamStart,
    TextDelta,
    Usage,
)
from app.adapters.llm.fake import FakeLlmClient, fail, reply
from app.adapters.llm.gemini import GeminiClient
from app.adapters.llm.ollama import OllamaClient
from app.adapters.llm.resilient import ResilientLlmClient

SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {
        "intent": {"type": "string", "enum": ["document_question", "identity"]},
        "confidence": {"type": "number", "minimum": 0, "maximum": 1},
    },
    "required": ["intent", "confidence"],
}
JSON_REPLY = '{"intent": "identity", "confidence": 0.9}'

ALL_TASKS = ("answer", "summarize", "rewrite", "intent", "history_summary")
SMALL_MODEL_TASKS = ("rewrite", "intent", "history_summary")
MAIN_MODEL_TASKS = ("answer", "summarize")
OPTIONAL_TASKS = SMALL_MODEL_TASKS


def ask(task: str = "intent", **changes: Any) -> LlmRequest:
    values: dict[str, Any] = {
        "task": task,
        "system": "Return JSON.",
        "messages": (LlmMessage("user", "who am i?"),),
        "max_output_tokens": 77,
        "temperature": 0.0,
    }
    return LlmRequest(**{**values, **changes})


# ---- Gemini --------------------------------------------------------------------------------------


class SdkStream:
    def __init__(self, items: Sequence[object]) -> None:
        self._items = list(items)

    def __aiter__(self) -> AsyncIterator[types.GenerateContentResponse]:
        return self._iterate()

    async def _iterate(self) -> AsyncIterator[types.GenerateContentResponse]:
        for item in self._items:
            yield item  # type: ignore[misc]

    async def aclose(self) -> None:
        return None


class StubModels:
    def __init__(self, items: Sequence[object] = ()) -> None:
        self._items = items
        self.calls: list[dict[str, Any]] = []

    async def generate_content_stream(self, **kwargs: Any) -> SdkStream:
        self.calls.append(kwargs)
        return SdkStream(self._items)


def text_piece(text: str, usage: tuple[int, int] | None = None) -> types.GenerateContentResponse:
    metadata = (
        types.GenerateContentResponseUsageMetadata(
            prompt_token_count=usage[0], candidates_token_count=usage[1]
        )
        if usage
        else None
    )
    return types.GenerateContentResponse(
        candidates=[
            types.Candidate(content=types.Content(role="model", parts=[types.Part(text=text)]))
        ],
        usage_metadata=metadata,
    )


async def _noop() -> None:
    return None


def gemini_with(models: StubModels) -> GeminiClient:
    sdk = SimpleNamespace(aio=SimpleNamespace(models=models, aclose=_noop))
    return GeminiClient(
        api_key="unused", model_main="main-model", model_small="small-model", client=sdk
    )


async def test_gemini_is_asked_for_json_in_the_schema_when_the_request_has_one() -> None:
    models = StubModels([text_piece(JSON_REPLY)])

    [event async for event in gemini_with(models).stream(ask(response_schema=SCHEMA))]

    config = models.calls[0]["config"]
    assert config.response_mime_type == "application/json"
    assert config.response_json_schema == SCHEMA
    assert config.response_schema is None  # the other field of the SDK stays unused


async def test_gemini_is_not_asked_for_json_when_the_request_has_no_schema() -> None:
    models = StubModels([text_piece("plain")])

    [event async for event in gemini_with(models).stream(ask("answer"))]

    config = models.calls[0]["config"]
    assert config.response_mime_type is None
    assert config.response_json_schema is None
    assert config.response_schema is None


async def test_a_schema_does_not_change_the_rest_of_the_gemini_config() -> None:
    models = StubModels([text_piece(JSON_REPLY)])

    [event async for event in gemini_with(models).stream(ask(response_schema=SCHEMA))]

    call = models.calls[0]
    assert call["config"].system_instruction == "Return JSON."
    assert call["config"].max_output_tokens == 77
    assert call["config"].temperature == 0.0
    assert [(c.role, c.parts[0].text) for c in call["contents"]] == [("user", "who am i?")]


@pytest.mark.parametrize("task", SMALL_MODEL_TASKS)
async def test_the_small_model_serves_the_structured_tasks_and_keeps_the_schema(task: str) -> None:
    models = StubModels([text_piece(JSON_REPLY, usage=(12, 7))])

    events = [
        event async for event in gemini_with(models).stream(ask(task, response_schema=SCHEMA))
    ]

    assert models.calls[0]["model"] == "small-model"
    assert models.calls[0]["config"].response_json_schema == SCHEMA
    assert events == [TextDelta(JSON_REPLY), Usage(12, 7, False)]


@pytest.mark.parametrize(
    ("task", "expected"),
    [(task, "small-model") for task in SMALL_MODEL_TASKS]
    + [(task, "main-model") for task in MAIN_MODEL_TASKS],
)
async def test_gemini_routes_every_task_to_the_small_or_the_main_model(
    task: str, expected: str
) -> None:
    models = StubModels([text_piece("ok")])
    client = gemini_with(models)

    [event async for event in client.stream(ask(task))]

    assert client.model_for(task) == expected  # type: ignore[arg-type]
    assert models.calls[0]["model"] == expected


async def test_complete_returns_the_json_text_of_a_structured_request() -> None:
    models = StubModels([text_piece('{"intent": "identity", '), text_piece('"confidence": 0.9}')])

    completion = await gemini_with(models).complete(ask(response_schema=SCHEMA))

    assert json.loads(completion.text) == {"intent": "identity", "confidence": 0.9}
    assert completion.model == "small-model"


# ---- Ollama --------------------------------------------------------------------------------------

BASE = "http://ollama.test:11434"


def ndjson(*lines: dict[str, object]) -> bytes:
    return ("\n".join(json.dumps(line) for line in lines) + "\n").encode()


def line(content: str, *, done: bool = False, **extra: object) -> dict[str, object]:
    return {"message": {"role": "assistant", "content": content}, "done": done, **extra}


OLLAMA_FINAL = line("", done=True, done_reason="stop", prompt_eval_count=9, eval_count=4)


@pytest.fixture
def router() -> respx.MockRouter:
    with respx.mock(base_url=BASE, assert_all_called=False) as mock:
        yield mock


def ollama() -> OllamaClient:
    return OllamaClient(base_url=BASE, model="llama-local", timeout_seconds=5, num_ctx=4096)


async def test_ollama_gets_the_schema_in_the_format_field(router: respx.MockRouter) -> None:
    route = router.post("/api/chat").respond(200, content=ndjson(line(JSON_REPLY), OLLAMA_FINAL))

    events = [event async for event in ollama().stream(ask(response_schema=SCHEMA))]

    body = json.loads(route.calls.last.request.content)
    assert body["format"] == SCHEMA
    assert events == [TextDelta(JSON_REPLY), Usage(9, 4, False)]


async def test_ollama_gets_no_format_field_without_a_schema(router: respx.MockRouter) -> None:
    route = router.post("/api/chat").respond(200, content=ndjson(line("hi"), OLLAMA_FINAL))

    [event async for event in ollama().stream(ask("answer"))]

    assert "format" not in json.loads(route.calls.last.request.content)


async def test_a_schema_does_not_change_the_rest_of_the_ollama_body(
    router: respx.MockRouter,
) -> None:
    route = router.post("/api/chat").respond(200, content=ndjson(line("{}"), OLLAMA_FINAL))

    [event async for event in ollama().stream(ask(response_schema=SCHEMA))]

    body = json.loads(route.calls.last.request.content)
    assert body["model"] == "llama-local"
    assert body["stream"] is True
    assert body["messages"] == [
        {"role": "system", "content": "Return JSON."},
        {"role": "user", "content": "who am i?"},
    ]
    assert body["options"] == {"temperature": 0.0, "num_predict": 77, "num_ctx": 4096}


@pytest.mark.parametrize("task", ALL_TASKS)
def test_one_local_model_serves_every_task(task: str) -> None:
    assert ollama().model_for(task) == "llama-local"  # type: ignore[arg-type]


# ---- the fake ------------------------------------------------------------------------------------


async def test_the_fake_filters_prompts_by_the_new_tasks() -> None:
    llm = FakeLlmClient(responder=lambda _: "ok")

    await llm.complete(ask("intent"))
    await llm.complete(ask("history_summary"))
    await llm.complete(ask("summarize"))

    assert len(llm.prompts("intent")) == 1
    assert len(llm.prompts("history_summary")) == 1
    assert len(llm.prompts("summarize")) == 1
    assert len(llm.prompts()) == 3


# ---- the resilient wrapper -----------------------------------------------------------------------


class FakeClock:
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


async def drain(client: ResilientLlmClient, request: LlmRequest) -> list[LlmEvent]:
    return [event async for event in client.stream(request)]


@pytest.mark.parametrize("task", OPTIONAL_TASKS)
@pytest.mark.parametrize(
    "error",
    [LlmTimeoutError(), LlmUnavailableError(), LlmUnavailableError(retryable=False)],
    ids=["timeout", "retryable", "not_retryable"],
)
async def test_an_optional_task_is_never_retried_whatever_the_failure(
    task: str, error: Exception
) -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(error))  # type: ignore[arg-type]
    fallback = FakeLlmClient([reply("never used")])

    with pytest.raises(type(error)):
        await drain(chain(primary, fallback, clock), ask(task))

    assert (primary.calls, fallback.calls, clock.sleeps) == (1, 0, [])


@pytest.mark.parametrize("task", OPTIONAL_TASKS)
async def test_an_optional_task_passes_the_request_and_its_schema_to_the_primary_unchanged(
    task: str,
) -> None:
    primary = FakeLlmClient([reply(JSON_REPLY, tokens_in=5, tokens_out=3)], small_model="gem-small")
    request = ask(task, response_schema=SCHEMA)

    events = await drain(chain(primary, None, FakeClock()), request)

    assert primary.requests == [request]
    assert events[0] == StreamStart("gem-small", False)
    assert [e.text for e in events if isinstance(e, TextDelta)] == [JSON_REPLY]
    assert events[-1] == Usage(5, 3, False)


@pytest.mark.parametrize("task", MAIN_MODEL_TASKS)
async def test_answer_and_summarize_keep_their_retries_and_the_fallback(task: str) -> None:
    clock = FakeClock()
    primary = FakeLlmClient(responder=lambda _: fail(LlmRateLimitedError()))
    fallback = FakeLlmClient([reply("local text")], main_model="llama")
    client = chain(primary, fallback, clock, backoff_base_seconds=1.0)

    events = await drain(client, ask(task, messages=(LlmMessage("user", "long text"),)))

    assert primary.calls == 3
    assert clock.sleeps == [1.0, 2.0]
    assert fallback.calls == 1
    assert events[0] == StreamStart("llama", True)


@pytest.mark.parametrize("task", MAIN_MODEL_TASKS)
async def test_answer_and_summarize_are_not_cut_at_the_short_timeout(task: str) -> None:
    class Slowish(FakeLlmClient):
        async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
            self.requests.append(request)
            await asyncio.sleep(0.15)
            yield TextDelta("worth waiting for")

    client = ResilientLlmClient(
        Slowish(),  # type: ignore[arg-type]
        None,
        primary_timeout_seconds=5.0,
        rewrite_timeout_seconds=0.05,
    )

    events = await drain(client, ask(task))

    assert [e.text for e in events if isinstance(e, TextDelta)] == ["worth waiting for"]


@pytest.mark.parametrize(
    ("task", "expected"),
    [(task, "gem-small") for task in SMALL_MODEL_TASKS]
    + [(task, "gem-main") for task in MAIN_MODEL_TASKS],
)
def test_the_resilient_client_reports_the_models_of_the_primary_for_every_task(
    task: str, expected: str
) -> None:
    primary = FakeLlmClient(main_model="gem-main", small_model="gem-small")
    fallback = FakeLlmClient(main_model="llama", small_model="llama")

    client = chain(primary, fallback, FakeClock())

    assert client.model_for(task) == expected  # type: ignore[arg-type]
