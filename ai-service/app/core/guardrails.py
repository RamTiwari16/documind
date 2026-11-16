"""Input guardrails (spec component 8, basic) and the names of the guardrail flags.

Two different outcomes, on purpose:

* A question that is empty or longer than 2,000 characters is *rejected* (the API answers 422;
  .NET already answers 400 before it gets here).
* A question that matches an injection pattern is only *flagged* (`input_injection_suspected`),
  and the turn goes on. Refusing would block honest questions about "instructions" or "rules".
  The real defences are structural: permission filtering before retrieval, `<documents>`
  delimiters, no tools, the output filter and the canary.

The flags are what the audit trail records, together with ids and counts, never text.
"""

from app.core import injection

MAX_QUESTION_CHARS = 2000

# Flags a turn can carry (they travel in `done.guardrailFlags`; the audit log stores them).
INPUT_INJECTION_SUSPECTED = "input_injection_suspected"
REWRITE_INJECTION_SUSPECTED = "rewrite_injection_suspected"
REWRITE_DISCARDED = "rewrite_discarded"  # a runaway-long rewrite: the user's words were used
NO_RELEVANT_CHUNKS = "no_relevant_chunks"
CHUNK_INJECTION_SUSPECTED = "retrieved_chunk_injection_suspected"
RETRIEVAL_FILTER_VIOLATION = "retrieval_filter_violation"
CONTEXT_TRIMMED = "context_trimmed"
OUTPUT_SANITIZED = "output_sanitized"
MODEL_SAID_NOT_FOUND = "model_said_not_found"
LLM_SAFETY_BLOCKED = "llm_safety_blocked"
ANSWER_TRUNCATED = "answer_truncated"
ANSWER_BLOCKED = "answer_blocked"
CANARY_LEAKED = "canary_leaked"


class QuestionRejectedError(ValueError):
    """The question breaks a hard rule (never contains the question itself)."""


def validate_question(question: str) -> str:
    """The trimmed question, or `QuestionRejectedError` when it is empty or too long."""
    trimmed = question.strip()
    if not trimmed:
        raise QuestionRejectedError("The question is empty.")
    if len(trimmed) > MAX_QUESTION_CHARS:
        raise QuestionRejectedError(f"The question is longer than {MAX_QUESTION_CHARS} characters.")
    return trimmed


def question_flags(question: str) -> list[str]:
    """`input_injection_suspected` when the question looks like an attack on the prompt."""
    return [INPUT_INJECTION_SUSPECTED] if injection.scan(question) else []
