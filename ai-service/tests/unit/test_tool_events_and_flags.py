"""M6 P8 and the audit names: the `tool` SSE event, the seven guardrail flags, and `/v1/chat`
carrying the event to the .NET relay."""

import json
import re
from collections.abc import AsyncGenerator
from typing import Any

import httpx
import pytest

from app.api.security import INTERNAL_API_KEY_HEADER
from app.config import Settings
from app.core import guardrails
from app.core.chat_models import (
    ChatEvent,
    ChatRequest,
    DoneEvent,
    MetaEvent,
    TokenEvent,
    ToolEvent,
    format_sse,
)
from app.main import create_app
from tests.conftest import TEST_API_KEY
from tests.unit.test_chat_api import body, parse_sse

TOOL_FLAGS = {
    "TOOL_USED": "tool_used",
    "TOOL_DENIED": "tool_denied",
    "TOOL_FAILED": "tool_failed",
    "TOOL_LIMIT_REACHED": "tool_limit_reached",
    "TOOL_CHOICE_DEFAULTED": "tool_choice_defaulted",
    "TOOL_RESULT_TRUNCATED": "tool_result_truncated",
    "TOOL_ARGS_INVALID": "tool_args_invalid",
}


@pytest.mark.parametrize(("constant", "value"), TOOL_FLAGS.items())
def test_the_tool_flag_names_are_stable_identifiers(constant: str, value: str) -> None:
    assert getattr(guardrails, constant) == value


def test_every_tool_flag_fits_the_audit_column_pattern() -> None:
    for flag in TOOL_FLAGS.values():
        assert re.fullmatch(r"[a-z0-9_.-]{1,50}", flag), flag


# ---- the event ----------------------------------------------------------------------------------


def test_a_tool_event_is_named_tool_and_carries_the_tool_and_its_status() -> None:
    event = ToolEvent("search_files", "running")

    assert event.name == "tool"
    assert event.payload() == {"name": "search_files", "status": "running"}


@pytest.mark.parametrize("status", ["running", "ok", "denied", "error"])
def test_a_tool_event_is_one_sse_event_on_two_lines(status: str) -> None:
    wire = format_sse(ToolEvent("get_audit_stats", status))  # type: ignore[arg-type]

    assert wire == f'event: tool\ndata: {{"name":"get_audit_stats","status":"{status}"}}\n\n'


def test_a_tool_event_matches_the_name_pattern_the_net_relay_accepts() -> None:
    from app.core.tools import TOOL_NAMES

    for name in TOOL_NAMES:
        assert re.fullmatch(r"[a-z_]{1,40}", name), name


class PlayedService:
    def __init__(self, events: list[ChatEvent]) -> None:
        self.events = events

    async def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]:
        for event in self.events:
            yield event


async def test_chat_streams_the_tool_event_before_the_answer_events(settings: Settings) -> None:
    played = PlayedService(
        [
            ToolEvent("search_files", "running"),
            ToolEvent("search_files", "ok"),
            MetaEvent("fake-main", "tools_answer.v1", "file_lookup"),
            TokenEvent("Found it."),
            DoneEvent(10, 2, False, ("tool_used",)),
        ]
    )
    app = create_app(settings, chat_service=played)

    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=app), base_url="http://ai-service"
    ) as client:
        response = await client.post(
            "/v1/chat", json=body(), headers={INTERNAL_API_KEY_HEADER: TEST_API_KEY}
        )

    events = parse_sse(response.text)
    assert [name for name, _ in events] == ["tool", "tool", "meta", "token", "done"]
    assert events[0][1] == {"name": "search_files", "status": "running"}
    assert events[1][1] == {"name": "search_files", "status": "ok"}
    assert events[-1][1]["guardrailFlags"] == ["tool_used"]


async def test_the_request_may_carry_tools_and_a_token_and_the_token_is_not_echoed(
    settings: Settings,
) -> None:
    seen: list[ChatRequest] = []

    class Spy:
        async def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]:
            seen.append(request)
            yield DoneEvent(0, 0, False, ())

    app = create_app(settings, chat_service=Spy())
    payload: dict[str, Any] = body(allowedTools=["search_files"], contextToken="ctx.abc.def")

    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=app), base_url="http://ai-service"
    ) as client:
        response = await client.post(
            "/v1/chat", json=payload, headers={INTERNAL_API_KEY_HEADER: TEST_API_KEY}
        )

    assert seen[0].allowed_tools == ["search_files"]
    assert seen[0].context_token == "ctx.abc.def"
    assert "ctx.abc.def" not in response.text
    assert "ctx.abc.def" not in json.dumps(repr(seen[0]))
