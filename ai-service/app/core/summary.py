"""The history summary (spec component 6, ADR-017 decision 6).

`history.messages` holds every message the .NET API has not yet covered with a summary (at most
20), oldest first. The last 6 are the window of the turn. When more than `SUMMARY_TRIGGER_MESSAGES`
of them are waiting, the small model summarises `previous summary + messages[:-6]`, so the new
summary covers `len(messages) - 6` messages, and the .NET API stores it with that count.

It runs after the answer, so it never delays the first token, and it is best effort: a model
error, an unusable reply or a reply that looks like an injection is a flag (`summary_failed`,
`summary_discarded`), never a failed turn. A summary is text a model wrote from a conversation, so
it is untrusted: it is cleaned, capped at 4,000 characters, scanned like a document and fenced
again whenever it goes into a prompt.

Known limit (the spec's design): messages 7 to 12 back are in neither the window nor the summary
until the next refresh.
"""

from collections.abc import Sequence
from dataclasses import dataclass
from typing import Final

from pydantic import BaseModel

from app.adapters.llm.base import LlmClient, LlmMessage, LlmRequest
from app.core import guardrails, injection
from app.core.chat_models import HISTORY_WINDOW, HistoryMessage
from app.core.neutralize import neutralize_text
from app.core.prompt_builder import MAX_SUMMARY_CHARS, PromptBuilder
from app.core.structured import TRANSIENT_RETRY_DELAY_SECONDS, complete_structured
from app.core.text import cap_utf16

SUMMARY_TRIGGER_MESSAGES: Final = 12
SUMMARY_MAX_OUTPUT_TOKENS: Final = 2_048  # the summary and room for a model that thinks


class SummaryReply(BaseModel):
    summary: str


@dataclass(frozen=True, slots=True)
class SummaryOutcome:
    text: str | None  # the new summary, or None when there is none to keep
    flag: str  # `summary_refreshed`, `summary_failed` or `summary_discarded`
    covers_messages: int = 0  # how many of the request's messages the new summary covers
    tokens_in: int = 0
    tokens_out: int = 0


def needs_summary(
    messages: Sequence[HistoryMessage], *, trigger: int = SUMMARY_TRIGGER_MESSAGES
) -> bool:
    """True when more than `trigger` messages are not covered by a summary yet."""
    return len(messages) > trigger


async def refresh_summary(
    *,
    llm: LlmClient,
    prompts: PromptBuilder,
    previous: str | None,
    messages: Sequence[HistoryMessage],
    deadline_seconds: float | None = None,
    retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS,
) -> SummaryOutcome:
    """Summarises the previous summary and every message older than the window of the last six."""
    older = list(messages[:-HISTORY_WINDOW])
    request = LlmRequest(
        task="history_summary",
        messages=(
            LlmMessage("user", prompts.render_history_summary(previous=previous, messages=older)),
        ),
        max_output_tokens=SUMMARY_MAX_OUTPUT_TOKENS,
        temperature=0.0,
    )
    result = await complete_structured(
        llm=llm,
        request=request,
        model=SummaryReply,
        deadline_seconds=deadline_seconds,
        retry_delay_seconds=retry_delay_seconds,
    )
    spent = {"tokens_in": result.tokens_in, "tokens_out": result.tokens_out}
    if result.value is None:
        return SummaryOutcome(None, guardrails.SUMMARY_FAILED, **spent)
    raw = result.value.summary
    if injection.scan(raw):
        return SummaryOutcome(None, guardrails.SUMMARY_DISCARDED, **spent)
    text = cap_utf16(neutralize_text(raw).strip(), MAX_SUMMARY_CHARS).rstrip()
    if not text:
        return SummaryOutcome(None, guardrails.SUMMARY_FAILED, **spent)
    return SummaryOutcome(text, guardrails.SUMMARY_REFRESHED, len(older), **spent)
