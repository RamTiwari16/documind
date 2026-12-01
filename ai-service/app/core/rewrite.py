"""Follow-up rewriting (spec component 6): "what about page 5?" becomes a standalone question.

The first question of a chat has no history, so it is never sent to a model for rewriting. With
history the small model is asked once, with temperature 0, for JSON (`{"question": "..."}`, a
response schema, rewrite.v2; M5). The text inside the JSON is the rewrite and every safeguard below
applies to it; a reply that is not that JSON is no rewrite. Its answer is used only as the *search
query* and as the question line of the prompt: it can never change which folders are searched
(those come from the caller), and anything odd about it (empty, several lines, far longer than the
question, or an injection pattern the question did not have) makes the turn fall back to the
user's own words; the last two set a flag (`rewrite_injection_suspected`,
`rewrite_discarded`). A failed rewrite is not a failed turn.
"""

import asyncio
import logging
import re
from collections.abc import Sequence
from dataclasses import dataclass

from pydantic import BaseModel, ValidationError

from app.adapters.llm.base import (
    LlmCircuitOpenError,
    LlmClient,
    LlmError,
    LlmMessage,
    LlmRequest,
)
from app.core import guardrails
from app.core.chat_models import HistoryMessage
from app.core.injection import scan as scan_for_injection
from app.core.neutralize import strip_invisible
from app.core.prompt_builder import PromptBuilder
from app.core.structured import (
    TRANSIENT_RETRY_DELAY_SECONDS,
    complete_with_transient_retry,
    deadline_at_for,
    retry_until_for,
    schema_for,
)

logger = logging.getLogger(__name__)

REWRITE_MAX_OUTPUT_TOKENS = 1_024  # the question, the JSON around it and room to think
MAX_REWRITE_CHARS = 500
_LABEL = re.compile(
    r"^(?:the\s+)?(?:standalone|rewritten|rewrite|follow-up)\s+question\s*:\s*", re.IGNORECASE
)
_WRAPPING = "\"'`*_ "


class RewriteReply(BaseModel):
    question: str


@dataclass(frozen=True, slots=True)
class RewriteOutcome:
    question: str
    rewritten: bool
    tokens_in: int | None = None
    tokens_out: int | None = None
    flag: str | None = None  # why a rewrite was not used (a guardrail flag), if it was not
    # The call was refused at once because the model's circuit breaker was open (no call, no wait).
    # The caller may ask again later: a classifier running beside it may have closed the breaker.
    circuit_open: bool = False


def is_runaway(rewritten: str, original: str) -> bool:
    """A rewrite is the question made standalone: a few words longer, not an essay."""
    return len(rewritten) > 2 * len(original) + 100


def rejection_flag(rewritten: str, original: str) -> str | None:
    """The guardrail flag for a rewrite that cannot be used, or None when it is fine.

    An injection pattern the user's own question did not have means the history (or a document
    quoted in it) put words in the model's mouth. A rewrite far longer than the question is just
    discarded: usually harmless, so it gets its own, milder flag."""
    if scan_for_injection(rewritten) and not scan_for_injection(original):
        return guardrails.REWRITE_INJECTION_SUSPECTED
    if is_runaway(rewritten, original):
        return guardrails.REWRITE_DISCARDED
    return None


def needs_rewrite(history: Sequence[HistoryMessage]) -> bool:
    """Only a question that follows earlier messages can be a follow-up."""
    return bool(history)


def parse_rewrite(raw: str, original: str) -> str:
    """The model's rewrite (the `question` of its JSON reply), or `original` when the reply is not
    that JSON or the text cannot be trusted as a question."""
    try:
        text_in_reply = RewriteReply.model_validate_json(raw, strict=True).question
    except ValidationError:
        return original
    lines = [
        line.strip() for line in strip_invisible(text_in_reply).strip().splitlines() if line.strip()
    ]
    if len(lines) != 1:
        return original
    text = _LABEL.sub("", lines[0]).strip(_WRAPPING)
    if not text or len(text) > MAX_REWRITE_CHARS:
        return original
    return text


async def rewrite_question(
    *,
    llm: LlmClient,
    prompts: PromptBuilder,
    history: Sequence[HistoryMessage],
    question: str,
    deadline_seconds: float | None = None,
    retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS,
) -> RewriteOutcome:
    """The rewrite, in one call (one more if the provider fails with a transient error), inside
    `deadline_seconds`. An unusable reply is not asked for again: the user's own words are used."""
    if not needs_rewrite(history):
        return RewriteOutcome(question, rewritten=False)
    request = LlmRequest(
        task="rewrite",
        messages=(LlmMessage("user", prompts.render_rewrite(history=history, question=question)),),
        max_output_tokens=REWRITE_MAX_OUTPUT_TOKENS,
        temperature=0.0,
        response_schema=schema_for(RewriteReply),
    )
    try:
        async with asyncio.timeout(deadline_seconds):
            completion = await complete_with_transient_retry(
                llm,
                request,
                retry_delay_seconds=retry_delay_seconds,
                retry_until=retry_until_for(deadline_seconds),
                deadline_at=deadline_at_for(deadline_seconds),
            )
    except (LlmError, TimeoutError) as error:
        logger.warning(
            "follow-up rewrite failed (%s): using the original question", type(error).__name__
        )
        return RewriteOutcome(
            question, rewritten=False, circuit_open=isinstance(error, LlmCircuitOpenError)
        )
    # A reply cut at the output limit is not the whole question, whatever it parses to.
    rewritten = question if completion.truncated else parse_rewrite(completion.text, question)
    flag = rejection_flag(rewritten, question)
    if flag is not None:
        return RewriteOutcome(
            question,
            rewritten=False,
            tokens_in=completion.tokens_in,
            tokens_out=completion.tokens_out,
            flag=flag,
        )
    return RewriteOutcome(
        rewritten,
        rewritten=rewritten != question,
        tokens_in=completion.tokens_in,
        tokens_out=completion.tokens_out,
    )
