"""Builders for the M6 tool tests: a fake executor (stands in for .NET), scripted tool choices,
tool results in the wire shape of docs/plan/M6.md, and a request that may use tools."""

import asyncio
import json
import uuid
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass
from typing import Any

from app.adapters.llm.base import LlmRequest
from app.adapters.llm.fake import FakeTurn
from app.adapters.tools.base import ToolOutcome
from app.core.chat_models import ChatRequest
from tests.chat_helpers import HR_FOLDER, make_request

CONTEXT_TOKEN = "ctx.SENTINEL-token-9f8e7d6c5b4a3210"
DOC_ID = "dddddddd-dddd-4ddd-8ddd-dddddddddddd"
DOC_UUID = uuid.UUID(DOC_ID)
OTHER_DOC_ID = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"
FOLDER_ID = str(HR_FOLDER)

ALL_TOOLS = (
    "list_my_folders",
    "search_files",
    "get_document_info",
    "summarize_document",
    "get_audit_stats",
)
NON_ADMIN_TOOLS = ALL_TOOLS[:4]


def tool_request(
    question: str = "Which folders can I read?",
    *,
    allowed_tools: Sequence[str] = NON_ADMIN_TOOLS,
    token: str | None = CONTEXT_TOKEN,
    role: str = "Viewer",
    **options: Any,
) -> ChatRequest:
    extra = {"allowedTools": list(allowed_tools), "contextToken": token}
    return make_request(question, role=role, extra=extra, **options)


# ---- scripted tool choices (the `tool_choice` task of the fake LLM) -----------------------------


def choice_json(action: str = "answer", tool: str = "", **arguments: str) -> str:
    """The small model's reply: `arguments` use the wire names (`nameQuery`, `documentId`, ...)."""
    body: dict[str, str] = {"action": action}
    if tool:
        body["tool"] = tool
    body.update(arguments)
    return json.dumps(body)


def choose(tool: str, **arguments: str) -> FakeTurn:
    return FakeTurn(chunks=(choice_json("tool", tool, **arguments),), tokens_in=20, tokens_out=5)


def no_tool() -> FakeTurn:
    return FakeTurn(chunks=(choice_json("answer"),), tokens_in=20, tokens_out=5)


def sequenced(**turns: Sequence[FakeTurn | str] | FakeTurn | str) -> Callable[[LlmRequest], Any]:
    """A `FakeLlmClient` responder that answers each task from its own list, in order; a single
    value is used for every call of the task. A task nobody scripted (or an exhausted list) fails
    the test, so an unexpected model call is visible."""
    queues = {
        task: list(value) if isinstance(value, list | tuple) else None
        for task, value in turns.items()
    }

    def respond(request: LlmRequest) -> FakeTurn | str:
        if request.task not in turns:
            raise AssertionError(f"unexpected {request.task} call to the model")
        queue = queues[request.task]
        if queue is None:
            single = turns[request.task]
            assert not isinstance(single, list | tuple)
            return single
        if not queue:
            raise AssertionError(f"too many {request.task} calls to the model")
        return queue.pop(0)

    return respond


# ---- tool results (what .NET answers with, `result` of `200 {status: ok, result: ...}`) ---------


def ok(result: Mapping[str, Any]) -> ToolOutcome:
    return ToolOutcome("ok", dict(result))


def folders_result(*names: str) -> dict[str, Any]:
    return {
        "folders": [
            {"id": str(uuid.uuid5(uuid.NAMESPACE_URL, name)), "name": name, "canWrite": False}
            for name in names
        ],
        "total": len(names),
        "truncated": False,
    }


def file_entry(
    file_name: str, *, document_id: str = DOC_ID, folder_name: str = "HR"
) -> dict[str, Any]:
    return {
        "documentId": document_id,
        "fileName": file_name,
        "folderId": FOLDER_ID,
        "folderName": folder_name,
        "status": "Ready",
    }


def search_result(*file_names: str, total: int | None = None) -> dict[str, Any]:
    return {
        "files": [file_entry(name) for name in file_names],
        "total": len(file_names) if total is None else total,
        "truncated": False,
    }


def summarize_result(
    *, found: bool = True, ready: bool = True, document_id: str = DOC_ID
) -> dict[str, Any]:
    if not found:
        return {"found": False}
    return {
        "found": True,
        "ready": ready,
        "documentId": document_id,
        "fileName": "leave.pdf",
        "folderId": FOLDER_ID,
    }


AUDIT_RESULT: dict[str, Any] = {
    "from": "2026-11-19",
    "to": "2026-11-26",
    "turns": {"answered": 40, "refused": 3, "noRelevantChunks": 5, "failed": 1, "blocked": 0},
    "tokensIn": 12000,
    "tokensOut": 3400,
    "avgLatencyMs": 2100,
    "topFlags": [{"flag": "intent_defaulted", "count": 4}],
    "toolCalls": {"total": 9, "byTool": {"search_files": 6, "list_my_folders": 3}},
    "logins": {"succeeded": 12, "failed": 2},
}


# ---- the fake executor --------------------------------------------------------------------------


@dataclass(frozen=True, slots=True)
class RecordedCall:
    name: str
    arguments: dict[str, str]
    context_token: str
    correlation_id: str


Responder = Callable[[str, Mapping[str, str]], ToolOutcome | Exception]


class FakeToolExecutor:
    """Takes the next scripted outcome (or an exception to raise), or asks `responder`. Every call
    is recorded exactly as it arrived. `delay` makes each call slow (a timeout test)."""

    def __init__(
        self,
        *outcomes: ToolOutcome | Exception,
        responder: Responder | None = None,
        delay: float = 0.0,
    ) -> None:
        self._outcomes = list(outcomes)
        self._responder = responder
        self._delay = delay
        self.calls: list[RecordedCall] = []

    @property
    def names(self) -> list[str]:
        return [call.name for call in self.calls]

    async def execute(
        self,
        *,
        name: str,
        arguments: Mapping[str, str],
        context_token: str,
        correlation_id: str,
    ) -> ToolOutcome:
        self.calls.append(RecordedCall(name, dict(arguments), context_token, correlation_id))
        if self._delay:
            await asyncio.sleep(self._delay)
        if self._outcomes:
            item: ToolOutcome | Exception = self._outcomes.pop(0)
        elif self._responder is not None:
            item = self._responder(name, arguments)
        else:
            raise AssertionError("the fake tool executor was called with nothing scripted")
        if isinstance(item, Exception):
            raise item
        return item
