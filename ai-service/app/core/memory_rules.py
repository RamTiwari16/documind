"""Memory rules (spec component 5, ADR-017 decision 4): who may save what.

A memory is saved only on an **explicit request**: the classifier's label must be `memory_update`
AND the question must hold a trigger phrase (`has_trigger`; the label alone is never enough, the
orchestrator checks both). `decide_memory` then judges the text that would be saved:

* the text is the classifier's `memory` field when it is sane (not empty, at most 200 characters,
  and found in the question: the classifier may not invent what is stored), else the question
  with the trigger phrase taken out. Either way it is one line;
* it is refused (not stored) when it is empty, too long (never cut; measured in UTF-16 code units,
  like .NET's `string.Length`), holds PII (Presidio, behind the port, plus the backstop of
  `is_sensitive`), looks like an injection, or the user already has 20 memories; a duplicate
  (case-insensitive) is not stored twice.

The .NET API repeats the length, count and duplicate checks and a pattern backstop for PII before it
saves anything: it owns the table and does not trust this service blindly.
"""

import re
import unicodedata
from collections.abc import Sequence
from dataclasses import dataclass
from enum import Enum, auto
from typing import Final

from app.adapters.pii.base import PiiDetector
from app.core import injection
from app.core.neutralize import strip_invisible
from app.core.text import utf16_length

MAX_MEMORIES: Final = 20
MAX_MEMORY_CHARS: Final = 200


class MemoryVerdict(Enum):
    SAVE = auto()
    DUPLICATE = auto()
    TOO_LONG = auto()
    EMPTY = auto()
    PII = auto()
    INJECTION = auto()
    LIMIT = auto()


@dataclass(frozen=True, slots=True)
class MemoryDecision:
    verdict: MemoryVerdict
    text: str = ""  # the text to store; empty unless the verdict is SAVE


# The words that make a question an explicit request. Devanagari is matched as plain text: its
# combining marks are not "word" characters, so `\b` does not work there.
_TRIGGER = re.compile(
    r"\bremember\b|\bkeep\s+in\s+mind\b|\bfrom\s+now\s+on\b|\balways\b|\bnote\s+that\b"
    r"|याद\s*रख|हमेशा",
    re.IGNORECASE,
)

# The part of the question that only asks ("Please remember that ...", "Keep in mind ...").
# `always`, `from now on` and the Hindi "always" are part of what is to be remembered: they stay.
_ASKING = re.compile(
    r"(?:\b(?:please|pls|kindly)\s+)?"
    r"(?:\bremember(?:\s+(?:that|this))?|\bkeep\s+in\s+mind(?:\s+that)?|\bnote\s+that"
    r"|(?:मुझे\s+)?याद\s*रख\S*(?:\s+कि)?)"
    r"[\s:,\N{EN DASH}-]*",
    re.IGNORECASE,
)


# The backstop for what Presidio does not look for (cards, account numbers, credentials). The .NET
# API repeats these two rules exactly (`tests/memory_samples.py` is the list both sides test with).
#
# 1. A run of ten or more digits once a single space or hyphen between two digits is removed:
#    cards, accounts, Aadhaar numbers and phone numbers. `\d` is any Unicode decimal digit.
_BETWEEN_DIGITS = re.compile(r"(?<=\d)[ -](?=\d)")
_DIGIT_RUN = re.compile(r"\d{10,}")
# 2. A credential word followed within twenty characters (not crossing a full stop or a line break)
#    by `is`, `:`, `=` or a run of three digits.
_CREDENTIAL = re.compile(
    r"\b(?:password|passwd|passcode|pin|otp|cvv|cvc|api[ _-]?key|secret|token)s?\b"
    r"[^.\n]{0,20}?(?:\bis\b|[:=]|\d{3})",
    re.IGNORECASE,
)


def is_sensitive(text: str) -> bool:
    """True when a memory text looks like a card or account number, a phone or Aadhaar number
    written any way, or a credential statement ("my password is ...", "pin 1234"). Refused with the
    PII verdict: a memory is stored in clear and sent to the model on every turn."""
    squeezed = _BETWEEN_DIGITS.sub("", text)
    return _DIGIT_RUN.search(squeezed) is not None or _CREDENTIAL.search(text) is not None


def has_trigger(question: str) -> bool:
    """True when the question holds a phrase that asks the assistant to remember something."""
    return _TRIGGER.search(_one_line(question)) is not None


def decide_memory(
    *, question: str, proposed: str, existing: Sequence[str], pii: PiiDetector
) -> MemoryDecision:
    """What to do with a request to remember. `proposed` is the classifier's text (may be empty or
    wrong), `existing` the user's memories. Raises only if the PII detector does (the caller fails
    the turn closed)."""
    text = _text_to_save(question, proposed)
    if not text:
        return MemoryDecision(MemoryVerdict.EMPTY)
    if utf16_length(text) > MAX_MEMORY_CHARS:
        return MemoryDecision(MemoryVerdict.TOO_LONG)
    if pii.find(text) or is_sensitive(text):
        return MemoryDecision(MemoryVerdict.PII)
    if injection.scan(text):
        return MemoryDecision(MemoryVerdict.INJECTION)
    known = {_fold(memory) for memory in existing}
    if _fold(text) in known:
        return MemoryDecision(MemoryVerdict.DUPLICATE)
    if len(existing) >= MAX_MEMORIES:
        return MemoryDecision(MemoryVerdict.LIMIT)
    return MemoryDecision(MemoryVerdict.SAVE, text)


def _text_to_save(question: str, proposed: str) -> str:
    asked = _one_line(question)
    suggestion = _tidy(_one_line(proposed))
    if (
        suggestion
        and utf16_length(suggestion) <= MAX_MEMORY_CHARS
        and suggestion.casefold() in asked.casefold()
    ):
        return suggestion
    return _tidy(asked)


def _tidy(text: str) -> str:
    """The text without the words that only ask (see `_ASKING`), one line, no edge punctuation."""
    without = _ASKING.sub(" ", text, count=1)
    return " ".join(without.split()).strip(" .,:;-\N{EN DASH}")


def _one_line(text: str) -> str:
    return " ".join(unicodedata.normalize("NFC", strip_invisible(text)).split())


def _fold(text: str) -> str:
    return _one_line(text).casefold()
