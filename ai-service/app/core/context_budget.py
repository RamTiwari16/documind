"""The token budget of a turn (spec component 11, docs/plan/M3.md decision 7).

Defaults from the spec: system 800, user context 200, memories 200, history 1,500, documents
4,000, answer 1,000. Tokens are counted with the local estimator of `tokens.py` (deliberately on
the high side), so a prompt that "fits" here fits for real.

What is guaranteed (and tested):

* The system prompt (rules, user line, canary) is **never trimmed**. The user line is bounded by
  construction: `user_field_chars` turns the user-context budget into a length for the name and
  the department.
* Every section stays within its own cap. The sum of the input sections (system, question,
  memories, history, documents) stays within `input_total` (by default the sum of the caps), unless
  the system prompt and the question alone are already larger.
* The summary of the older chat (M5) is the oldest history: its tokens count in the history cap
  and it is dropped first, whole (never cut), before any message.
* When the total is too large, trimming goes in the order of the spec: the summary, then the oldest
  messages, then the lowest-scoring chunks, and only then memories. The highest-scoring chunk is
  the last piece of context to go. A chunk is dropped whole, never cut in the middle.
"""

from collections.abc import Sequence
from dataclasses import dataclass

from app.core.chat_models import HistoryMessage
from app.core.neutralize import neutralize_text, single_line
from app.core.prompt_builder import MAX_MEMORY_CHARS, memories_as_preferences, prepare_summary
from app.core.retrieval import RetrievedChunk
from app.core.tokens import estimate_tokens

# The tags and attributes around a chunk (`<document n="12" name="" page="123">` and its end tag)
# and the framing of a chat message, in estimated tokens (checked against the real templates).
CHUNK_OVERHEAD_TOKENS = 32
MESSAGE_OVERHEAD_TOKENS = 4
USER_LINE_OVERHEAD_TOKENS = 30  # "User: (, )", the role and a little slack
SUMMARY_OVERHEAD_TOKENS = 45  # the `<conversation_summary>` fence and its lead-in line (qa.v2)
MIN_USER_FIELD_CHARS = 10


@dataclass(frozen=True, slots=True)
class BudgetLimits:
    system: int = 800
    user_context: int = 200
    memories: int = 200
    history: int = 1_500
    documents: int = 4_000
    answer: int = 1_000
    input_total: int | None = None  # None: the five input caps added up

    @property
    def total_input(self) -> int:
        if self.input_total is not None:
            return self.input_total
        return self.system + self.user_context + self.memories + self.history + self.documents

    @property
    def user_field_chars(self) -> int:
        """Characters allowed for the user's name and for the department (one token per
        character is the worst case of the estimator, so this bounds the user line)."""
        return max(MIN_USER_FIELD_CHARS, (self.user_context - USER_LINE_OVERHEAD_TOKENS) // 2)


@dataclass(frozen=True, slots=True)
class FittedContext:
    chunks: list[RetrievedChunk]
    history: list[HistoryMessage]
    memories: list[str]
    summary: str
    system_tokens: int
    question_tokens: int
    memories_tokens: int
    history_tokens: int  # the messages and the summary
    documents_tokens: int
    trimmed: bool

    @property
    def input_tokens(self) -> int:
        return (
            self.system_tokens
            + self.question_tokens
            + self.memories_tokens
            + self.history_tokens
            + self.documents_tokens
        )


def chunk_tokens(chunk: RetrievedChunk) -> int:
    return (
        estimate_tokens(neutralize_text(chunk.text))
        + estimate_tokens(chunk.file_name)
        + CHUNK_OVERHEAD_TOKENS
    )


def message_tokens(message: HistoryMessage) -> int:
    return estimate_tokens(message.content) + MESSAGE_OVERHEAD_TOKENS


def summary_tokens(summary: str) -> int:
    """The cost of the summary block of the prompt: the text as it is rendered (cleaned, tags
    defused, capped) and the fence around it. 0 for no summary."""
    prepared = prepare_summary(summary)
    return estimate_tokens(prepared) + SUMMARY_OVERHEAD_TOKENS if prepared else 0


def memories_tokens(memories: Sequence[str]) -> int:
    cleaned = [single_line(memory, MAX_MEMORY_CHARS) for memory in memories]
    return estimate_tokens(memories_as_preferences(cleaned)) if cleaned else 0


def fit_context(
    *,
    limits: BudgetLimits,
    system_tokens: int,
    question_tokens: int,
    chunks: Sequence[RetrievedChunk],
    history: Sequence[HistoryMessage],
    memories: Sequence[str],
    summary: str = "",
) -> FittedContext:
    """Trims the summary, history, chunks and memories to the budget.

    `system_tokens` is the system prompt *without* memories (they are budgeted on their own).
    `chunks` must be in rank order (best first), which is how retrieval returns them.
    """
    kept_chunks = sorted(chunks, key=lambda chunk: chunk.n)
    kept_history = list(history)
    kept_memories = list(memories)
    kept_summary = summary
    trimmed = False

    # The cost of each piece is worked out once; the loops below only add and subtract.
    chunk_costs = {chunk.n: chunk_tokens(chunk) for chunk in kept_chunks}
    message_costs = [message_tokens(message) for message in kept_history]
    documents = sum(chunk_costs.values())
    summary_cost = summary_tokens(kept_summary)
    conversation = sum(message_costs) + summary_cost  # the summary is the oldest history
    remembered = memories_tokens(kept_memories)

    def drop_oldest_message() -> None:
        nonlocal conversation
        # The oldest message goes, and any assistant message left at the front: a conversation
        # must start with the user.
        conversation -= message_costs.pop(0)
        kept_history.pop(0)
        while kept_history and kept_history[0].role != "user":
            conversation -= message_costs.pop(0)
            kept_history.pop(0)

    def drop_summary() -> None:
        nonlocal conversation, kept_summary, summary_cost
        conversation -= summary_cost
        kept_summary, summary_cost = "", 0

    def drop_lowest_chunk() -> None:
        nonlocal documents
        documents -= chunk_costs.pop(kept_chunks.pop().n)

    def drop_last_memory() -> None:
        nonlocal remembered
        kept_memories.pop()
        remembered = memories_tokens(kept_memories)

    # Each section within its own cap.
    while kept_memories and remembered > limits.memories:
        drop_last_memory()
        trimmed = True
    while (kept_summary or kept_history) and conversation > limits.history:
        if kept_summary:
            drop_summary()
        else:
            drop_oldest_message()
        trimmed = True
    while kept_chunks and documents > limits.documents:
        drop_lowest_chunk()
        trimmed = True

    # Then the whole, in the order of the spec: the summary, the oldest messages, the lowest-scoring
    # chunks, the memories.
    while system_tokens + question_tokens + remembered + conversation + documents > (
        limits.total_input
    ):
        if kept_summary:
            drop_summary()
        elif kept_history:
            drop_oldest_message()
        elif kept_chunks:
            drop_lowest_chunk()
        elif kept_memories:
            drop_last_memory()
        else:
            break
        trimmed = True

    return FittedContext(
        chunks=kept_chunks,
        history=kept_history,
        memories=kept_memories,
        summary=kept_summary,
        system_tokens=system_tokens,
        question_tokens=question_tokens,
        memories_tokens=remembered,
        history_tokens=conversation,
        documents_tokens=documents,
        trimmed=trimmed,
    )
