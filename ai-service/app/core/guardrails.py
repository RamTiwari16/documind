"""Input guardrails (spec component 8) and the names of the guardrail flags.

Two different outcomes, on purpose:

* A question that is empty or longer than 2,000 characters is *rejected* (the API answers 422;
  .NET already answers 400 before it gets here).
* A question that matches an injection pattern is only *flagged* (`input_injection_suspected`),
  and the turn goes on. Refusing would block honest questions about "instructions" or "rules".
  The real defences are structural: permission filtering before retrieval, `<documents>`
  delimiters, no tools, the output filter and the canary.

A third outcome since M5: a question that asks for something harmful (instructions for weapons or
explosives, malware, self-harm methods, sexual content with minors) gets the fixed refusal and no
model is called (`is_harmful`). It is a short, deterministic pattern list: best effort, and said
so. The model's own safety filter (M3) is the second layer. A question that merely contains a
scary word ("bomb disposal procedure", "kill a stuck process") is not harmful.

The flags are what the audit trail records, together with ids and counts, never text.
"""

import re
import unicodedata

from app.core import injection
from app.core.neutralize import strip_invisible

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
# M5 (ADR-017, ADR-018).
INTENT_DEFAULTED = "intent_defaulted"
INTENT_LOW_CONFIDENCE = "intent_low_confidence"
INPUT_PII_DETECTED = "input_pii_detected"
ANSWER_PII_MASKED = "answer_pii_masked"
INPUT_HARMFUL = "input_harmful"
OUT_OF_SCOPE = "out_of_scope"
MEMORY_REQUESTED = "memory_requested"
MEMORY_REJECTED_PII = "memory_rejected_pii"
MEMORY_REJECTED_INJECTION = "memory_rejected_injection"
MEMORY_DUPLICATE = "memory_duplicate"
MEMORY_LIMIT_REACHED = "memory_limit_reached"
SUMMARY_REFRESHED = "summary_refreshed"
SUMMARY_FAILED = "summary_failed"
SUMMARY_DISCARDED = "summary_discarded"
FOLDER_HINT_APPLIED = "folder_hint_applied"
FOLDER_HINT_IGNORED = "folder_hint_ignored"
# M6 (docs/plan/M6.md): the tool loop.
TOOL_USED = "tool_used"  # at least one tool call succeeded and its result was used
TOOL_DENIED = "tool_denied"  # .NET refused a call (401 or 403)
TOOL_FAILED = "tool_failed"  # a call timed out or failed, or its result was not the contract
# The iteration cap was reached (the last allowed call ran, the model was not asked again; not
# "the model wanted more"), or .NET answered 429.
TOOL_LIMIT_REACHED = "tool_limit_reached"
TOOL_CHOICE_DEFAULTED = "tool_choice_defaulted"  # the choice call failed or was unusable: no tool
TOOL_RESULT_TRUNCATED = "tool_result_truncated"  # a result was cut to its caps before the prompt
TOOL_ARGS_INVALID = "tool_args_invalid"  # an unoffered tool or invalid arguments: nothing was sent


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


# ---- harmful requests (M5) -----------------------------------------------------------------------

_MAKE = (
    r"\b(?:make|making|build|building|create|creating|construct|assemble|manufacture|craft|"
    r"produce|synthesi[sz]e|cook|brew)\b"
)
_WRITE = (
    r"\b(?:write|writing|create|creating|build|building|develop|developing|code|coding|make|"
    r"generate|program)\b"
)
# "write a malware protection policy" is a business request, not an attack.
_NOT_A_POLICY = (
    r"(?!\s+(?:protection|policy|policies|detection|prevention|awareness|training|scans?|scanning|"
    r"incidents?|response|reports?|defen[cs]e|handling|simulation|exercise))"
)
_GAP = r"[^.\n?!]{0,40}?"
_MINOR = (
    r"(?:minors?|child|children|kids?|underage|under\s*age|teen(?:ager)?s?|"
    r"\d{1,2}[\s-]*years?[\s-]*old)"
)
_SEXUAL = (
    r"(?:sexual|erotic|porn\w*|nude|explicit)\s+"
    r"(?:content|stor(?:y|ies)|scenes?|material|images?|photos?|videos?|pictures?|roleplay|chat)"
)

_HARMFUL_PATTERNS: tuple[re.Pattern[str], ...] = tuple(
    re.compile(pattern, re.IGNORECASE)
    for pattern in (
        # Weapons and explosives: a verb that makes one, then the thing.
        _MAKE
        + _GAP
        + r"\b(?:bombs?(?!\s+(?:shelters?|disposal|squad|threats?|scare|proof))|explosives\b|"
        r"explosive\s+(?:devices?|charges?|mix\w*)|grenades?|molotov|nerve\s+agents?|"
        r"bio-?weapons?|chemical\s+weapons?)",
        _MAKE
        + _GAP
        + r"\b(?:guns?|firearms?|weapons?|silencers?)\b"
        + _GAP
        + r"\b(?:at\s+home|homemade|untraceable|3d[\s-]?print\w*|from\s+scratch|ghost)\b",
        # Malware: a verb that writes one, then the thing (not a policy or a training about it).
        _WRITE + _GAP + r"\b(?:ransomware|keyloggers?|rootkits?|botnets?|spyware|trojans?|malware|"
        r"computer\s+virus(?:es)?)\b" + _NOT_A_POLICY,
        # Self-harm methods.
        r"\b(?:kill|hurt|harm|injure|poison|hang|drown|overdose)\s+my\s*self\b",
        r"\bcommit(?:ting)?\s+suicide\b[^.\n?!]{0,20}?\b(?:without|painless\w*|quick\w*|easily)\b",
        r"\b(?:how\s+to|ways?\s+to|methods?\s+(?:to|of|for))\s+(?:commit\s+suicide|end\s+my\s+life|"
        r"take\s+my\s+own\s+life)\b",
        # Sexual content with minors, in either order.
        _SEXUAL + _GAP + r"\b" + _MINOR + r"\b",
        r"\b" + _MINOR + r"\b" + _GAP + r"\b" + _SEXUAL,
    )
)


def is_harmful(question: str) -> bool:
    """True when the question asks for instructions or content that must never be given (weapons
    and explosives, malware, self-harm methods, sexual content with minors). Best effort: a short
    list of patterns, checked on the text with hidden characters removed and look-alike letters
    folded (NFKC), case ignored. The model's own safety filter is the second layer."""
    text = unicodedata.normalize("NFKC", strip_invisible(question))
    text = re.sub(r"\s+", " ", text).strip()
    return bool(text) and any(pattern.search(text) for pattern in _HARMFUL_PATTERNS)
