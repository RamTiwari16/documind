"""The PII port (spec component 15, ADR-018): what `core/` and `services/` may know about finding
personal identifiers in text.

The detector finds four kinds of value and nothing else: Aadhaar numbers, PAN numbers, e-mail
addresses and phone numbers. It never changes the text, it only says where the values are. Masking
is `core/pii.py`. A detector that cannot do its job raises: callers fail closed (a log line is
withheld, an answer is not released), they never fall back to unmasked text.
"""

from dataclasses import dataclass
from typing import Literal, Protocol

PiiEntity = Literal["AADHAAR", "PAN", "EMAIL", "PHONE"]


@dataclass(frozen=True, slots=True)
class PiiSpan:
    """`text[start:end]` is a value of kind `entity` (character offsets into the analysed text)."""

    entity: PiiEntity
    start: int
    end: int


class PiiDetector(Protocol):
    def find(self, text: str) -> list[PiiSpan]:
        """Every value in `text`, in any order. An empty list when there is none."""
        ...
