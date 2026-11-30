"""The Ollama adapter against its wire format (respx stands in for the server)."""

import json

import httpx
import pytest
import respx

from app.adapters.llm.base import (
    LlmError,
    LlmMessage,
    LlmRateLimitedError,
    LlmRequest,
    LlmTimeoutError,
    LlmUnavailableError,
    TextDelta,
    Usage,
)
from app.adapters.llm.ollama import OllamaClient

BASE = "http://ollama.test:11434"
SECRET = "SECRET-PROMPT-TEXT"


def ndjson(*lines: dict[str, object]) -> bytes:
    return ("\n".join(json.dumps(line) for line in lines) + "\n").encode()


def line(content: str, *, done: bool = False, **extra: object) -> dict[str, object]:
    return {
        "model": "llama-local",
        "message": {"role": "assistant", "content": content},
        "done": done,
        **extra,
    }


FINAL = line("", done=True, done_reason="stop", prompt_eval_count=42, eval_count=7)


@pytest.fixture
def router() -> respx.MockRouter:
    with respx.mock(base_url=BASE, assert_all_called=False) as mock:
        yield mock


def client() -> OllamaClient:
    return OllamaClient(base_url=BASE, model="llama-local", timeout_seconds=5, num_ctx=4096)


async def read_into(seen: list[object]) -> None:
    async for event in client().stream(ask()):
        seen.append(event)


def ask(**changes: object) -> LlmRequest:
    values: dict[str, object] = {
        "task": "answer",
        "system": "Be brief.",
        "messages": (
            LlmMessage("user", "hi"),
            LlmMessage("assistant", "hello"),
            LlmMessage("user", SECRET),
        ),
        "max_output_tokens": 111,
        "temperature": 0.3,
    }
    return LlmRequest(**{**values, **changes})  # type: ignore[arg-type]


async def test_the_request_is_a_streaming_chat_call_with_the_limits_and_the_context_size(
    router: respx.MockRouter,
) -> None:
    route = router.post("/api/chat").respond(200, content=ndjson(line("ok"), FINAL))

    [_, _] = [event async for event in client().stream(ask())]

    body = json.loads(route.calls.last.request.content)
    assert body["model"] == "llama-local"
    assert body["stream"] is True
    assert body["messages"] == [
        {"role": "system", "content": "Be brief."},
        {"role": "user", "content": "hi"},
        {"role": "assistant", "content": "hello"},
        {"role": "user", "content": SECRET},
    ]
    assert body["options"] == {"temperature": 0.3, "num_predict": 111, "num_ctx": 4096}


async def test_text_and_the_final_token_counts_are_streamed(router: respx.MockRouter) -> None:
    router.post("/api/chat").respond(200, content=ndjson(line("Twenty "), line("days [1]."), FINAL))

    events = [event async for event in client().stream(ask())]

    assert events == [TextDelta("Twenty "), TextDelta("days [1]."), Usage(42, 7, False)]


async def test_hitting_the_prediction_limit_is_reported_as_truncated(
    router: respx.MockRouter,
) -> None:
    router.post("/api/chat").respond(
        200,
        content=ndjson(line("cut"), line("", done=True, done_reason="length", eval_count=111)),
    )

    events = [event async for event in client().stream(ask())]

    assert events[-1] == Usage(None, 111, True)


async def test_a_system_message_is_left_out_when_there_is_no_system_text(
    router: respx.MockRouter,
) -> None:
    route = router.post("/api/chat").respond(200, content=ndjson(line("ok"), FINAL))

    [event async for event in client().stream(ask(system=""))]

    assert json.loads(route.calls.last.request.content)["messages"][0]["role"] == "user"


async def test_blank_lines_and_empty_pieces_are_ignored(router: respx.MockRouter) -> None:
    router.post("/api/chat").respond(
        200, content=b"\n" + ndjson(line(""), line("a"), FINAL) + b"\n\n"
    )

    events = [event async for event in client().stream(ask())]

    assert [e.text for e in events if isinstance(e, TextDelta)] == ["a"]


@pytest.mark.parametrize(
    ("status", "expected", "retryable"),
    [
        (429, LlmRateLimitedError, True),
        (504, LlmTimeoutError, True),
        (500, LlmUnavailableError, True),
        (502, LlmUnavailableError, True),
        (404, LlmUnavailableError, False),  # the model was never pulled
        (400, LlmUnavailableError, False),
    ],
)
async def test_http_errors_become_typed_errors(
    router: respx.MockRouter, status: int, expected: type[LlmError], retryable: bool
) -> None:
    router.post("/api/chat").respond(status, json={"error": f"nope {SECRET}"})

    with pytest.raises(expected) as raised:
        [event async for event in client().stream(ask())]

    assert raised.value.retryable is retryable
    assert SECRET not in str(raised.value)


async def test_an_error_line_after_the_stream_began_is_an_error_not_text(
    router: respx.MockRouter,
) -> None:
    router.post("/api/chat").respond(
        200, content=ndjson(line("Twenty "), {"error": f"the runner crashed {SECRET}"})
    )
    seen: list[object] = []

    with pytest.raises(LlmUnavailableError) as raised:
        await read_into(seen)

    assert seen == [TextDelta("Twenty ")]
    assert SECRET not in str(raised.value)


@pytest.mark.parametrize("garbage", [b"not json at all\n", b"[1, 2, 3]\n", b'"text"\n'])
async def test_a_line_that_is_not_a_json_object_is_an_error(
    router: respx.MockRouter, garbage: bytes
) -> None:
    router.post("/api/chat").respond(200, content=garbage)

    with pytest.raises(LlmUnavailableError):
        [event async for event in client().stream(ask())]


async def test_an_unreachable_server_is_unavailable_and_retryable(router: respx.MockRouter) -> None:
    router.post("/api/chat").mock(side_effect=httpx.ConnectError("refused"))

    with pytest.raises(LlmUnavailableError) as raised:
        [event async for event in client().stream(ask())]

    assert raised.value.retryable is True


async def test_a_read_timeout_is_a_timeout(router: respx.MockRouter) -> None:
    router.post("/api/chat").mock(side_effect=httpx.ReadTimeout("slow"))

    with pytest.raises(LlmTimeoutError):
        [event async for event in client().stream(ask())]


async def test_complete_collects_the_stream(router: respx.MockRouter) -> None:
    router.post("/api/chat").respond(200, content=ndjson(line("Hello "), line("there"), FINAL))

    completion = await client().complete(ask(task="rewrite"))

    assert (completion.text, completion.model) == ("Hello there", "llama-local")
    assert (completion.tokens_in, completion.tokens_out) == (42, 7)


def test_one_local_model_serves_both_tasks() -> None:
    assert client().model_for("answer") == client().model_for("rewrite") == "llama-local"


async def test_the_client_can_be_closed() -> None:
    http = httpx.AsyncClient(base_url=BASE)
    ollama = OllamaClient(base_url=BASE, model="m", client=http)

    await ollama.aclose()

    assert http.is_closed


def test_the_default_client_ignores_proxy_variables(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("HTTP_PROXY", "http://proxy.invalid:3128")

    ollama = OllamaClient(base_url=BASE, model="m")

    assert ollama._client.trust_env is False
