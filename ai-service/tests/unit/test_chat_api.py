"""`POST /v1/chat` through the ASGI app (C10): the key, the event stream, 422, and no leaks."""

import io
import json
import logging
import uuid
from collections.abc import AsyncGenerator
from typing import Any

import httpx
import pytest
from fastapi import FastAPI

from app.adapters.llm.fake import FakeLlmClient
from app.api.security import INTERNAL_API_KEY_HEADER
from app.config import Settings
from app.core.chat_models import ChatEvent, ChatRequest, MetaEvent, TokenEvent
from app.core.fallback import NOT_FOUND
from app.correlation import correlation_id_var
from app.logging_config import JsonFormatter
from app.main import create_app
from tests.chat_helpers import (
    HR_FOLDER,
    USER_ID,
    KeywordEmbedder,
    answering,
    chunk_point,
    orchestrator_for,
    seeded_store,
)
from tests.conftest import TEST_API_KEY

AUTH = {INTERNAL_API_KEY_HEADER: TEST_API_KEY}
QUESTION = "SECRET-QUESTION-TEXT what is the leave policy?"


def body(**changes: Any) -> dict[str, Any]:
    base: dict[str, Any] = {
        "chatId": str(uuid.uuid4()),
        "correlationId": None,
        "question": "What is the leave policy?",
        "user": {
            "id": str(USER_ID),
            "name": "Asha Rao",
            "role": "Viewer",
            "department": "HR",
            "language": "en",
        },
        "allowedFolderIds": [str(HR_FOLDER)],
        "allowedTools": [],
        "memories": [],
        "history": {"summary": None, "messages": []},
        "contextToken": None,
    }
    return {**base, **changes}


def parse_sse(text: str) -> list[tuple[str, dict[str, Any]]]:
    events: list[tuple[str, dict[str, Any]]] = []
    for block in filter(None, text.split("\n\n")):
        lines = block.split("\n")
        assert len(lines) == 2, f"an event is exactly two lines: {block!r}"
        assert lines[0].startswith("event: ")
        assert lines[1].startswith("data: ")
        events.append(
            (lines[0].removeprefix("event: "), json.loads(lines[1].removeprefix("data: ")))
        )
    return events


def client_for(app: FastAPI) -> httpx.AsyncClient:
    return httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://ai-service")


async def real_app(settings: Settings, script: list[Any] | None = None) -> FastAPI:
    store = await seeded_store(
        chunk_point(
            folder=HR_FOLDER, text="Leave policy: 20 days of leave.", file_name="leave.pdf", page=3
        )
    )
    llm = FakeLlmClient(script if script is not None else [answering("Twenty days ", "[1].")])
    return create_app(
        settings, chat_service=orchestrator_for(store, llm, embedder=KeywordEmbedder())
    )


class ScriptedService:
    """A chat service that plays the given events, then optionally raises."""

    def __init__(self, events: list[ChatEvent], then: Exception | None = None) -> None:
        self.events = events
        self.then = then
        self.closed = False
        self.correlation_seen: str | None = None
        self.requests: list[ChatRequest] = []

    async def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]:
        self.requests.append(request)
        self.correlation_seen = correlation_id_var.get()
        try:
            for event in self.events:
                yield event
            if self.then is not None:
                raise self.then
        finally:
            self.closed = True


# ---- authentication (default deny) ------------------------------------------------------------


async def test_chat_without_the_internal_key_is_401(settings: Settings) -> None:
    async with client_for(await real_app(settings)) as client:
        response = await client.post("/v1/chat", json=body())

    assert response.status_code == 401
    assert "SECRET" not in response.text


@pytest.mark.parametrize("key", ["", "wrong-key", TEST_API_KEY + "x"])
async def test_chat_with_a_wrong_key_is_401(settings: Settings, key: str) -> None:
    async with client_for(await real_app(settings)) as client:
        response = await client.post(
            "/v1/chat", json=body(), headers={INTERNAL_API_KEY_HEADER: key}
        )

    assert response.status_code == 401


async def test_an_unauthenticated_malformed_body_is_refused_before_it_is_parsed(
    settings: Settings,
) -> None:
    async with client_for(await real_app(settings)) as client:
        response = await client.post(
            "/v1/chat", content=b"{broken", headers={"Content-Type": "application/json"}
        )

    assert response.status_code == 401  # not 422: the body was never read


async def test_health_stays_public_and_docs_stay_hidden(settings: Settings) -> None:
    async with client_for(await real_app(settings)) as client:
        assert (await client.get("/health")).status_code == 200
        assert (await client.get("/docs", headers=AUTH)).status_code == 404


# ---- the stream ---------------------------------------------------------------------------------


async def test_a_turn_streams_meta_tokens_citations_and_done_in_that_order(
    settings: Settings,
) -> None:
    async with client_for(await real_app(settings)) as client:
        response = await client.post("/v1/chat", json=body(), headers=AUTH)

    assert response.status_code == 200
    assert response.headers["content-type"].startswith("text/event-stream")
    assert response.headers["cache-control"] == "no-store"
    assert response.headers["x-accel-buffering"] == "no"
    events = parse_sse(response.text)
    # M5 (ADR-018): with answer masking on, text is released a sentence at a time, so the two pieces
    # the model sent arrive as one token event (they were two before the masker existed).
    assert [name for name, _ in events] == ["meta", "token", "citations", "done"]
    data = dict(events)
    assert data["meta"] == {
        "intent": "document_question",
        "model": "fake-main",
        "templateVersion": "system.v2",
    }
    assert "".join(d["text"] for n, d in events if n == "token") == "Twenty days [1]."
    [citation] = data["citations"]["citations"]
    assert (citation["n"], citation["fileName"], citation["page"]) == (1, "leave.pdf", 3)
    assert set(citation) == {"n", "documentId", "fileName", "page"}
    assert data["done"] == {
        "tokensIn": 120,
        "tokensOut": 15,
        "fallbackUsed": False,
        "guardrailFlags": [],
    }


async def test_the_not_found_answer_is_a_normal_stream_without_an_llm_call(
    settings: Settings,
) -> None:
    async with client_for(await real_app(settings, script=[])) as client:
        response = await client.post(
            "/v1/chat", json=body(question="Tell me about Mars"), headers=AUTH
        )

    events = parse_sse(response.text)
    assert [name for name, _ in events] == ["meta", "token", "done"]
    assert events[0][1]["model"] == "none"
    assert events[1][1]["text"] == NOT_FOUND["en"]
    assert events[2][1]["guardrailFlags"] == ["no_relevant_chunks"]


async def test_a_blocked_answer_ends_the_stream_with_an_error_event(settings: Settings) -> None:
    async with client_for(
        await real_app(settings, script=[answering("No citation at all. Nothing else.")])
    ) as client:
        response = await client.post("/v1/chat", json=body(), headers=AUTH)

    events = parse_sse(response.text)
    assert [name for name, _ in events] == ["meta", "token", "error"]
    assert events[-1][1]["code"] == "answer_blocked"
    assert set(events[-1][1]) == {"code", "message"}


async def test_an_empty_folder_list_is_answered_with_the_not_found_message(
    settings: Settings,
) -> None:
    async with client_for(await real_app(settings, script=[])) as client:
        response = await client.post("/v1/chat", json=body(allowedFolderIds=[]), headers=AUTH)

    events = parse_sse(response.text)
    assert events[1][1]["text"] == NOT_FOUND["en"]


async def test_a_question_of_exactly_two_thousand_characters_is_accepted(
    settings: Settings,
) -> None:
    async with client_for(await real_app(settings, script=[])) as client:
        response = await client.post("/v1/chat", json=body(question="x" * 2000), headers=AUTH)

    assert response.status_code == 200


# ---- validation: 422 with no text of the request -----------------------------------------------


def _without(key: str) -> dict[str, Any]:
    payload = body()
    del payload[key]
    return payload


@pytest.mark.parametrize(
    ("payload", "field"),
    [
        (body(question="x" * 2001), "question"),
        (body(question="   "), "question"),
        (body(question=""), "question"),
        (_without("question"), "question"),
        (_without("allowedFolderIds"), "allowedFolderIds"),
        (_without("user"), "user"),
        (_without("chatId"), "chatId"),
        (body(allowedFolderIds=["not-a-uuid"]), "allowedFolderIds.0"),
        (body(allowedFolderIds=[str(uuid.uuid4()) for _ in range(501)]), "allowedFolderIds"),
        (body(user={**body()["user"], "role": "Root"}), "user.role"),
        (
            body(history={"messages": [{"role": "user", "content": "m"}] * 21}),
            "history.messages",
        ),
    ],
)
async def test_an_invalid_body_is_422_with_field_names_and_codes_only(
    settings: Settings, payload: dict[str, Any], field: str
) -> None:
    secret_text = "SECRET-QUESTION-TEXT"
    if payload.get("question") and payload["question"].strip():
        payload = {**payload, "question": secret_text + payload["question"]}
    async with client_for(await real_app(settings)) as client:
        response = await client.post("/v1/chat", json=payload, headers=AUTH)

    assert response.status_code == 422
    assert secret_text not in response.text
    detail = response.json()
    assert detail["detail"] == "The request is invalid."
    assert field in {item["field"] for item in detail["errors"]}
    assert all(set(item) == {"field", "code"} for item in detail["errors"])
    assert "input" not in response.text
    assert "Traceback" not in response.text


async def test_the_422_for_a_long_question_does_not_echo_the_question(settings: Settings) -> None:
    long_question = "SECRET-QUESTION-TEXT " * 200
    async with client_for(await real_app(settings)) as client:
        response = await client.post("/v1/chat", json=body(question=long_question), headers=AUTH)

    assert response.status_code == 422
    assert "SECRET" not in response.text


async def test_a_body_that_is_not_json_is_422_without_its_text(settings: Settings) -> None:
    async with client_for(await real_app(settings)) as client:
        response = await client.post(
            "/v1/chat",
            content=b'{"question": "SECRET-QUESTION-TEXT',
            headers={**AUTH, "Content-Type": "application/json"},
        )

    assert response.status_code == 422
    assert "SECRET" not in response.text


async def test_unknown_fields_in_the_body_are_ignored(settings: Settings) -> None:
    async with client_for(await real_app(settings, script=[])) as client:
        response = await client.post(
            "/v1/chat", json=body(futureField={"a": 1}, question="Tell me about Mars"), headers=AUTH
        )

    assert response.status_code == 200


# ---- failures never leak -----------------------------------------------------------------------


async def test_an_exception_mid_stream_becomes_an_internal_error_event_without_a_trace(
    settings: Settings,
) -> None:
    service = ScriptedService(
        [MetaEvent("m", "t"), TokenEvent("partial")],
        then=RuntimeError("SECRET-TRACE /srv/app/x.py"),
    )
    app = create_app(settings, chat_service=service)  # type: ignore[arg-type]

    async with client_for(app) as client:
        response = await client.post("/v1/chat", json=body(), headers=AUTH)

    assert response.status_code == 200
    events = parse_sse(response.text)
    assert [name for name, _ in events] == ["meta", "token", "error"]
    assert events[-1][1]["code"] == "internal_error"
    for forbidden in ("SECRET-TRACE", "Traceback", "RuntimeError", "x.py"):
        assert forbidden not in response.text


async def test_an_exception_before_any_event_is_also_an_error_event(settings: Settings) -> None:
    service = ScriptedService([], then=ValueError("SECRET-TRACE"))
    app = create_app(settings, chat_service=service)  # type: ignore[arg-type]

    async with client_for(app) as client:
        response = await client.post("/v1/chat", json=body(), headers=AUTH)

    assert [name for name, _ in parse_sse(response.text)] == ["error"]
    assert "SECRET" not in response.text


async def test_the_exception_text_is_not_logged_only_its_type(
    settings: Settings, caplog: pytest.LogCaptureFixture
) -> None:
    app = create_app(settings, chat_service=ScriptedService([], then=ValueError(QUESTION)))  # type: ignore[arg-type]

    with caplog.at_level(logging.DEBUG):
        async with client_for(app) as client:
            await client.post("/v1/chat", json=body(question=QUESTION), headers=AUTH)

    assert "SECRET-QUESTION-TEXT" not in caplog.text
    assert "ValueError" in caplog.text


async def test_nothing_of_the_question_the_chunks_or_the_answer_is_logged(
    settings: Settings, caplog: pytest.LogCaptureFixture
) -> None:
    app = await real_app(settings, script=[answering("Twenty days ", "[1].")])

    with caplog.at_level(logging.DEBUG):
        async with client_for(app) as client:
            await client.post("/v1/chat", json=body(question=QUESTION), headers=AUTH)

    logged = caplog.text.lower()
    for fragment in ("secret-question-text", "twenty days", "20 days of leave", TEST_API_KEY):
        assert fragment.lower() not in logged


async def test_a_service_that_is_not_ready_answers_503(settings: Settings) -> None:
    app = create_app(settings, chat_service=ScriptedService([]))  # type: ignore[arg-type]
    del app.state.chat_service

    async with client_for(app) as client:
        response = await client.post("/v1/chat", json=body(), headers=AUTH)

    assert response.status_code == 503


# ---- correlation id ----------------------------------------------------------------------------


async def test_the_correlation_id_header_reaches_the_turn_and_comes_back(
    settings: Settings,
) -> None:
    service = ScriptedService([MetaEvent("m", "t")])
    app = create_app(settings, chat_service=service)  # type: ignore[arg-type]

    async with client_for(app) as client:
        response = await client.post(
            "/v1/chat", json=body(), headers={**AUTH, "X-Correlation-Id": "trace-42"}
        )

    assert service.correlation_seen == "trace-42"
    assert response.headers["x-correlation-id"] == "trace-42"


async def test_the_body_correlation_id_is_used_when_there_is_no_header(settings: Settings) -> None:
    service = ScriptedService([MetaEvent("m", "t")])
    app = create_app(settings, chat_service=service)  # type: ignore[arg-type]

    async with client_for(app) as client:
        await client.post("/v1/chat", json=body(correlationId="from-body"), headers=AUTH)

    assert service.correlation_seen == "from-body"


@pytest.mark.parametrize("bad", ["has spaces", "line\nbreak", "x" * 200, "semi;colon", "tab\there"])
async def test_an_unsafe_correlation_id_is_replaced_by_a_generated_one(
    settings: Settings, bad: str
) -> None:
    service = ScriptedService([MetaEvent("m", "t")])
    app = create_app(settings, chat_service=service)  # type: ignore[arg-type]

    async with client_for(app) as client:
        response = await client.post(
            "/v1/chat", json=body(), headers={**AUTH, "X-Correlation-Id": bad}
        )

    assert service.correlation_seen not in (None, bad)
    assert response.headers["x-correlation-id"] == service.correlation_seen


# ---- the client goes away ------------------------------------------------------------------------


async def test_a_client_that_disconnects_closes_the_turn_so_the_model_call_is_cancelled(
    settings: Settings,
) -> None:
    service = ScriptedService(
        [MetaEvent("m", "t"), TokenEvent("one"), TokenEvent("two"), TokenEvent("three")]
    )
    app = create_app(settings, chat_service=service)  # type: ignore[arg-type]
    payload = json.dumps(body()).encode()
    sent: list[dict[str, Any]] = []

    async def receive() -> dict[str, Any]:
        return {"type": "http.request", "body": payload, "more_body": False}

    async def send(message: dict[str, Any]) -> None:
        sent.append(message)
        if len(sent) >= 3:  # the start, the first event, then the client is gone
            raise OSError("client disconnected")

    scope = {
        "type": "http",
        "asgi": {"version": "3.0", "spec_version": "2.4"},
        "http_version": "1.1",
        "method": "POST",
        "path": "/v1/chat",
        "raw_path": b"/v1/chat",
        "query_string": b"",
        "headers": [
            (b"content-type", b"application/json"),
            (b"content-length", str(len(payload)).encode()),
            (INTERNAL_API_KEY_HEADER.lower().encode(), TEST_API_KEY.encode()),
        ],
        "client": ("127.0.0.1", 5000),
        "server": ("ai-service", 8000),
    }

    with pytest.raises(Exception):  # noqa: B017, PT011 (Starlette reports a disconnect as an error)
        await app(scope, receive, send)

    assert service.closed is True
    assert len(sent) == 3  # nothing was written after the disconnect


async def test_every_log_line_of_a_turn_carries_the_correlation_id(settings: Settings) -> None:
    stream = io.StringIO()
    handler = logging.StreamHandler(stream)
    handler.setFormatter(JsonFormatter())
    root = logging.getLogger()
    previous_level = root.level
    root.addHandler(handler)
    root.setLevel(logging.INFO)

    class LoggingService(ScriptedService):
        async def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]:
            logging.getLogger("app.test").info("inside the turn")
            yield MetaEvent("m", "t")

    try:
        app = create_app(settings, chat_service=LoggingService([]))  # type: ignore[arg-type]
        async with client_for(app) as client:
            await client.post(
                "/v1/chat", json=body(), headers={**AUTH, "X-Correlation-Id": "trace-from-header"}
            )
    finally:
        root.removeHandler(handler)
        root.setLevel(previous_level)

    lines = [json.loads(line) for line in stream.getvalue().splitlines() if line.strip()]
    [line] = [entry for entry in lines if entry["message"] == "inside the turn"]
    assert line["correlationId"] == "trace-from-header"
