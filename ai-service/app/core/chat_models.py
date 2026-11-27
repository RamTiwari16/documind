"""The `POST /v1/chat` contract (spec 4.5, pinned in docs/plan/M3.md): the request and the events.

The request is validated at the door with Pydantic (spec: validation at every boundary). Anything
the API cannot trust is bounded here: the question (1..2,000 characters after trimming), the
folder list (at most 500), the history (at most 20 messages, of which 6 are used), the user's
strings. `allowedFolderIds` has no default on purpose: a request without it is rejected, so a
missing list can never mean "every folder".

M5 adds `folders` (the readable folders' names, used only to resolve a folder hint) and the events
`memory` and `summary` (for the .NET API; never forwarded to the browser). M6 adds the event `tool`
(forwarded to the browser) and gives `allowedTools` and `contextToken` their meaning; the context
token is only ever handed to the tool executor.

Events are plain dataclasses with a `payload()` in the camel-case wire form. `format_sse` writes
one event as `event: <name>`, one line of JSON in `data:` and a blank line.
"""

import json
from dataclasses import dataclass
from typing import Annotated, Any, ClassVar, Literal
from uuid import UUID

from pydantic import BaseModel, BeforeValidator, ConfigDict, Field, field_validator
from pydantic.alias_generators import to_camel

from app.core.citations import Citation
from app.core.fallback import Language
from app.core.guardrails import validate_question
from app.core.neutralize import strip_invisible

Role = Literal["Admin", "Manager", "Viewer"]

MAX_FOLDERS = 500
MAX_HISTORY_MESSAGES = 20
HISTORY_WINDOW = 6  # spec 5.1 step 4: the last six messages are used


def _empty_if_none(value: object) -> object:
    """.NET serialises "nothing" as null; an optional text or list means empty, not invalid.
    (`allowedFolderIds` is deliberately not like this: a null list is rejected.)"""
    return "" if value is None else value


def _empty_list_if_none(value: object) -> object:
    return [] if value is None else value


class _Wire(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True, extra="ignore")


class ChatUser(_Wire):
    id: UUID
    name: str = Field(max_length=200)
    role: Role
    department: Annotated[str, BeforeValidator(_empty_if_none)] = Field(default="", max_length=200)
    language: Language = "en"


class HistoryMessage(_Wire):
    role: Literal["user", "assistant"]
    content: str = Field(max_length=20_000)


class History(_Wire):
    # The summary of the messages older than `messages` (M5); null until a chat has one.
    summary: str | None = Field(default=None, max_length=4_000)
    messages: Annotated[list[HistoryMessage], BeforeValidator(_empty_list_if_none)] = Field(
        default_factory=list, max_length=MAX_HISTORY_MESSAGES
    )


class Memory(_Wire):
    id: UUID
    text: str = Field(max_length=500)


class FolderInfo(_Wire):
    """A readable folder's id and name. Names are only a lookup table for a folder hint
    (`core/intent.resolve_folder_hint`); `allowedFolderIds` stays the only authority."""

    id: UUID
    name: str = Field(max_length=200)


class ChatRequest(_Wire):
    chat_id: UUID
    correlation_id: str | None = Field(default=None, max_length=128)
    question: str
    user: ChatUser
    allowed_folder_ids: list[UUID] = Field(max_length=MAX_FOLDERS)
    folders: Annotated[list[FolderInfo], BeforeValidator(_empty_list_if_none)] = Field(
        default_factory=list, max_length=MAX_FOLDERS
    )
    allowed_tools: Annotated[list[str], BeforeValidator(_empty_list_if_none)] = Field(
        default_factory=list, max_length=50
    )
    memories: Annotated[list[Memory], BeforeValidator(_empty_list_if_none)] = Field(
        default_factory=list, max_length=20
    )
    history: History = Field(default_factory=History)
    context_token: str | None = Field(default=None, max_length=4_096, repr=False)

    @field_validator("question", mode="before")
    @classmethod
    def _clean_question(cls, value: object) -> object:
        # Invisible characters go first so they cannot hide text or pad a short question.
        return validate_question(strip_invisible(value)) if isinstance(value, str) else value


@dataclass(frozen=True, slots=True)
class MetaEvent:
    name: ClassVar[str] = "meta"
    model: str
    template_version: str
    intent: str = "document_question"

    def payload(self) -> dict[str, Any]:
        return {
            "intent": self.intent,
            "model": self.model,
            "templateVersion": self.template_version,
        }


@dataclass(frozen=True, slots=True)
class TokenEvent:
    name: ClassVar[str] = "token"
    text: str

    def payload(self) -> dict[str, Any]:
        return {"text": self.text}


@dataclass(frozen=True, slots=True)
class CitationsEvent:
    name: ClassVar[str] = "citations"
    citations: tuple[Citation, ...]

    def payload(self) -> dict[str, Any]:
        return {
            "citations": [
                {"n": c.n, "documentId": c.document_id, "fileName": c.file_name, "page": c.page}
                for c in self.citations
            ]
        }


@dataclass(frozen=True, slots=True)
class DoneEvent:
    name: ClassVar[str] = "done"
    tokens_in: int
    tokens_out: int
    fallback_used: bool
    guardrail_flags: tuple[str, ...]

    def payload(self) -> dict[str, Any]:
        return {
            "tokensIn": self.tokens_in,
            "tokensOut": self.tokens_out,
            "fallbackUsed": self.fallback_used,
            "guardrailFlags": list(self.guardrail_flags),
        }


@dataclass(frozen=True, slots=True)
class MemoryEvent:
    """ "Save this as a memory for the caller" (M5). Read by the .NET API, never sent on to the
    browser. At most one per turn, before `done`."""

    name: ClassVar[str] = "memory"
    text: str

    def payload(self) -> dict[str, Any]:
        return {"text": self.text}


@dataclass(frozen=True, slots=True)
class SummaryEvent:
    """The new history summary (M5): it covers the first `covers_messages` of the history messages
    the request carried. Read by the .NET API, never sent on to the browser. At most one per turn,
    before `done`."""

    name: ClassVar[str] = "summary"
    text: str
    covers_messages: int

    def payload(self) -> dict[str, Any]:
        return {"text": self.text, "coversMessages": self.covers_messages}


ToolEventStatus = Literal["running", "ok", "denied", "error"]


@dataclass(frozen=True, slots=True)
class ToolEvent:
    """A tool call is about to run (`running`) or has finished (`ok`, `denied`, `error`). Sent
    before
    and after each call; forwarded to the browser as a small status line. Carries only the tool's
    name and a status: never an argument, a result or the context token. (`name` is the SSE event
    name like on every event, so the tool is called `tool`; on the wire the payload says `name`.)"""

    name: ClassVar[str] = "tool"
    tool: str
    status: ToolEventStatus

    def payload(self) -> dict[str, Any]:
        return {"name": self.tool, "status": self.status}


@dataclass(frozen=True, slots=True)
class ErrorEvent:
    name: ClassVar[str] = "error"
    code: str
    message: str

    def payload(self) -> dict[str, Any]:
        return {"code": self.code, "message": self.message}


ChatEvent = (
    MetaEvent
    | TokenEvent
    | CitationsEvent
    | MemoryEvent
    | SummaryEvent
    | ToolEvent
    | DoneEvent
    | ErrorEvent
)

# JSON allows U+2028 and U+2029 inside strings, but some SSE and JavaScript consumers treat them
# as line breaks: they are written escaped so `data:` is always exactly one line.
_LINE_BREAKS = {0x2028: "\\u2028", 0x2029: "\\u2029"}


def format_sse(event: ChatEvent) -> str:
    data = json.dumps(event.payload(), ensure_ascii=False, separators=(",", ":"))
    return f"event: {event.name}\ndata: {data.translate(_LINE_BREAKS)}\n\n"
