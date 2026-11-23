"""Intent classification (spec component 10, ADR-017): what does the user want from this turn?

The small model reads the user's own words (never a document) and answers in JSON: an intent,
a confidence, a memory text (for "remember that ...") and a folder name (for "in the Finance
folder"). The answer is data, never a decision about access:

* The label must be one of the nine in `INTENTS`; anything else is invalid output. Invalid (or
  truncated) output is asked for once more, then the turn falls back to `document_question` (flag
  `intent_defaulted`). A transient provider error (5xx, 429) is retried once after a short pause;
  a timeout, a safety block or a rejected key falls back at once. All of it shares ONE deadline
  (the small-model timeout), so up to three calls are possible but the time is bounded.
* A confidence below the minimum also means `document_question` (flag `intent_low_confidence`),
  and the memory and folder fields are dropped with it. When the chat has history, the labels that
  a follow-up is most often mistaken for (`out_of_scope`, `small_talk`, `identity`, `app_help`)
  need a confidence of at least `HISTORY_MIN_CONFIDENCE`: "and for 2024?" is a question about
  the documents, not small talk. The classifier also sees the last messages of the chat.
* The classifier can only pick among actions the caller may already take. Its folder text can only
  narrow the search to folders the caller can read (`resolve_folder_hint`), never widen it.
"""

import re
from collections.abc import Sequence
from dataclasses import dataclass
from enum import Enum, auto
from typing import Final, Literal, get_args
from uuid import UUID

from pydantic import BaseModel, Field

from app.adapters.llm.base import LlmClient, LlmMessage, LlmRequest
from app.core import guardrails
from app.core.chat_models import FolderInfo, HistoryMessage
from app.core.prompt_builder import PromptBuilder
from app.core.structured import TRANSIENT_RETRY_DELAY_SECONDS, complete_structured

IntentLabel = Literal[
    "document_question",
    "document_summary",
    "file_lookup",
    "identity",
    "app_help",
    "memory_update",
    "admin_query",
    "small_talk",
    "out_of_scope",
]
INTENTS: Final[tuple[str, ...]] = get_args(IntentLabel)
DEFAULT_INTENT: Final = "document_question"

INTENT_MAX_OUTPUT_TOKENS = 1_024  # four short fields and room for a model that thinks
DEFAULT_MIN_CONFIDENCE = 0.5
HISTORY_MIN_CONFIDENCE = 0.8
# Labels that a short follow-up is mistaken for when the classifier sees no context.
_FOLLOW_UP_LOOKALIKES: Final = frozenset({"out_of_scope", "small_talk", "identity", "app_help"})
CONTEXT_MESSAGES = 2  # how many of the last messages the classifier is shown
MAX_HINT_CHARS = 200
MIN_HINT_CHARS = 2


class Handler(Enum):
    """The six ways a turn can go."""

    RAG_QA = auto()
    RAG_LOOKUP = auto()
    RAG_SUMMARY = auto()
    DIRECT = auto()
    MEMORY = auto()
    REFUSE = auto()


_ROUTES: Final[dict[str, Handler]] = {
    "document_question": Handler.RAG_QA,
    "document_summary": Handler.RAG_SUMMARY,
    "file_lookup": Handler.RAG_LOOKUP,
    "identity": Handler.DIRECT,
    "app_help": Handler.DIRECT,
    "small_talk": Handler.DIRECT,
    "admin_query": Handler.DIRECT,
    "memory_update": Handler.MEMORY,
    "out_of_scope": Handler.REFUSE,
}


def route(label: str) -> Handler:
    """The handler of a label. An unknown label raises `KeyError`: nothing is ever routed by it."""
    return _ROUTES[label]


class IntentReply(BaseModel):
    """What the classifier must return. Optional fields are empty strings, not null (Gemini's
    schema subset has no null)."""

    intent: IntentLabel
    confidence: float = Field(ge=0.0, le=1.0)
    memory: str = ""
    folder: str = ""


@dataclass(frozen=True, slots=True)
class IntentOutcome:
    intent: str
    confidence: float
    memory: str = ""
    folder: str = ""
    flag: str | None = None  # why the label was not used as given (a guardrail flag), if it was not
    tokens_in: int = 0
    tokens_out: int = 0


async def classify_intent(
    *,
    llm: LlmClient,
    prompts: PromptBuilder,
    question: str,
    history: Sequence[HistoryMessage] = (),
    min_confidence: float = DEFAULT_MIN_CONFIDENCE,
    deadline_seconds: float | None = None,
    retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS,
) -> IntentOutcome:
    """`history` is the window of the chat (the last messages are shown to the classifier as
    context; it is never an instruction)."""
    recent = list(history)[-CONTEXT_MESSAGES:]
    request = LlmRequest(
        task="intent",
        messages=(LlmMessage("user", prompts.render_intent(question=question, recent=recent)),),
        max_output_tokens=INTENT_MAX_OUTPUT_TOKENS,
        temperature=0.0,
    )
    result = await complete_structured(
        llm=llm,
        request=request,
        model=IntentReply,
        deadline_seconds=deadline_seconds,
        retry_delay_seconds=retry_delay_seconds,
    )
    reply = result.value
    if reply is None:
        # Invalid twice, or the provider failed: the user is asked about their documents.
        return IntentOutcome(
            DEFAULT_INTENT,
            0.0,
            flag=guardrails.INTENT_DEFAULTED,
            tokens_in=result.tokens_in,
            tokens_out=result.tokens_out,
        )
    unsure = reply.confidence < min_confidence or (
        bool(history)
        and reply.intent in _FOLLOW_UP_LOOKALIKES
        and reply.confidence < HISTORY_MIN_CONFIDENCE
    )
    if unsure:
        return IntentOutcome(
            DEFAULT_INTENT,
            reply.confidence,
            flag=guardrails.INTENT_LOW_CONFIDENCE,
            tokens_in=result.tokens_in,
            tokens_out=result.tokens_out,
        )
    return IntentOutcome(
        reply.intent,
        reply.confidence,
        memory=reply.memory,
        folder=reply.folder,
        tokens_in=result.tokens_in,
        tokens_out=result.tokens_out,
    )


@dataclass(frozen=True, slots=True)
class FolderHintResult:
    folder_ids: list[UUID]
    flag: str | None


def resolve_folder_hint(
    *, hint: str, folders: Sequence[FolderInfo], allowed_folder_ids: Sequence[UUID]
) -> FolderHintResult:
    """The folders to search: a subset of `allowed_folder_ids`, always.

    `hint` is the classifier's folder text. It is matched, as plain text (casefolded; never a
    pattern), against the names of the folders that are in `allowed_folder_ids`, on whole words
    only: a folder matches when the hint is a word (or words) of its name, or when its whole name
    is a word (or words) of the hint. "hr" matches "HR Policies", not "Shared Docs" or "Chronicle".
    A match narrows the search to the matching folders (flag `folder_hint_applied`). No match, no
    folder list, or an odd hint keeps the full allowed set (flag `folder_hint_ignored`); an empty
    hint keeps it without a flag. A folder the caller cannot read is never looked at."""
    allowed = list(dict.fromkeys(allowed_folder_ids))
    needle = hint.strip().casefold()
    if not needle or not allowed:
        return FolderHintResult(allowed, None)
    if not MIN_HINT_CHARS <= len(needle) <= MAX_HINT_CHARS:
        return FolderHintResult(allowed, guardrails.FOLDER_HINT_IGNORED)
    readable = set(allowed)
    matching = {
        info.id for info in folders if info.id in readable and _name_matches(info.name, needle)
    }
    if not matching:
        return FolderHintResult(allowed, guardrails.FOLDER_HINT_IGNORED)
    return FolderHintResult(
        [folder_id for folder_id in allowed if folder_id in matching],
        guardrails.FOLDER_HINT_APPLIED,
    )


def _name_matches(name: str, needle: str) -> bool:
    folded = name.strip().casefold()
    if not folded:
        return False
    return _has_word(folded, needle) or _has_word(needle, folded)


def _has_word(haystack: str, words: str) -> bool:
    """True when `words` occurs in `haystack` and is not glued to more letters or digits."""
    return re.search(rf"(?<!\w){re.escape(words)}(?!\w)", haystack) is not None
