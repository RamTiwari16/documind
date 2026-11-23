"""Masking personal identifiers (spec component 15, ADR-018): in a text, and in an answer while it
streams.

The detector (`adapters/pii/base.py`) says where the values are; this module replaces them. A
value becomes its kind between single angle quotation marks (U+2039 and U+203A), for example the
word PHONE between them: no bracket, no angle bracket, no quote and no digit, so neither the
markdown nor the HTML filter, nor a citation marker, can mistake it for anything else (and the
detector does not find a placeholder again).

Everything here fails closed: a detector that raises makes the call raise. Nothing is ever released
unmasked because the check could not run.
"""

import re
from collections.abc import Sequence
from typing import Final, get_args

from app.adapters.pii.base import PiiDetector, PiiEntity, PiiSpan

_OPEN: Final = "\N{SINGLE LEFT-POINTING ANGLE QUOTATION MARK}"
_CLOSE: Final = "\N{SINGLE RIGHT-POINTING ANGLE QUOTATION MARK}"
PLACEHOLDERS: Final = {entity: f"{_OPEN}{entity}{_CLOSE}" for entity in get_args(PiiEntity)}

# The stream masker holds text back until a sentence ends: a full stop, `!`, `?` or the Devanagari
# danda followed by whitespace (so not the stop in `12.50` or in an address), or a line ends. Only
# whitespace after the mark proves the sentence is over, so "Done." at the very end of what has
# arrived is not a sentence end yet. A line break right after a digit is a line end only when the
# next character is known and is not a digit: a number can wrap there (`98765`, a line break,
# `43210` is one number to the detector), so it is held until more text shows what follows. The
# greedy prefix finds the LAST such place.
_LAST_SENTENCE_END: Final = re.compile(
    r".*(?:[.!?\N{DEVANAGARI DANDA}]\s|(?<!\d)\n|(?<=\d)\n(?=\D))", re.DOTALL
)
# Without a sentence end the text is released anyway once more than this much is waiting, at
# whitespace, always keeping the last `_KEPT_TAIL` characters: a value that is still arriving
# (an Aadhaar number is 14 characters, a phone number at most about 20) is then in the tail, never
# cut in two. Streaming granularity is a sentence, or this many characters at most.
_FORCE_AFTER: Final = 600
_KEPT_TAIL: Final = 40


def mask_text(text: str, spans: Sequence[PiiSpan]) -> str:
    """`text` with every span replaced by the placeholder of its kind. Overlapping spans are
    merged into their union, named after the longest of them (the earliest, then the alphabetically
    first kind, on a tie), so the result never depends on the order of `spans`."""
    pieces: list[str] = []
    cursor = 0
    for group in _overlapping_groups(spans):
        winner = min(group, key=lambda span: (span.start - span.end, span.start, span.entity))
        pieces.append(text[cursor : min(span.start for span in group)])
        pieces.append(PLACEHOLDERS[winner.entity])
        cursor = max(span.end for span in group)
    pieces.append(text[cursor:])
    return "".join(pieces)


def _overlapping_groups(spans: Sequence[PiiSpan]) -> list[list[PiiSpan]]:
    groups: list[list[PiiSpan]] = []
    reach = -1
    for span in sorted(spans, key=lambda item: (item.start, item.end, item.entity)):
        if groups and span.start < reach:
            groups[-1].append(span)
            reach = max(reach, span.end)
        else:
            groups.append([span])
            reach = span.end
    return groups


def mask(text: str, detector: PiiDetector) -> str:
    return mask_text(text, detector.find(text))


def has_pii(text: str, detector: PiiDetector) -> bool:
    return bool(detector.find(text))


class PiiStreamMasker:
    """Masks an answer as it streams, and gives the same output however the text is cut into pieces.

    `feed` takes the next piece and returns what may be shown now; `finish` returns the rest. Text
    is held back until a sentence or a line ends (or, for a very long run, until the force flush
    described above), and only whole segments are analysed, so a value split across two pieces is
    still found whole. After the stream's last piece call `finish`. `masked` says whether any value
    was replaced. A detector failure raises out of `feed` or `finish`; the held-back text is never
    released unmasked.
    """

    def __init__(self, detector: PiiDetector) -> None:
        self._detector = detector
        self._pending = ""
        self._finished = False
        self.masked = False

    def feed(self, text: str) -> str:
        if self._finished:
            return ""
        self._pending += text
        return self._release_what_is_ready()

    def finish(self) -> str:
        if self._finished:
            return ""
        self._finished = True
        released = self._release_what_is_ready()
        masked_rest = self._mask(self._pending)
        self._pending = ""
        return released + masked_rest

    def _release_what_is_ready(self) -> str:
        released: list[str] = []
        sentence_end = _LAST_SENTENCE_END.match(self._pending)
        if sentence_end is not None:
            released.append(self._release(sentence_end.end()))
        while len(self._pending) > _FORCE_AFTER and (cut := self._forced_cut()) is not None:
            released.append(self._release(cut))
        return "".join(released)

    def _release(self, cut: int) -> str:
        masked = self._mask(self._pending[:cut])
        self._pending = self._pending[cut:]  # only after the segment was checked successfully
        return masked

    def _forced_cut(self) -> int | None:
        """Where to cut a long run: just after the last whitespace that leaves at least
        `_KEPT_TAIL` characters waiting and is not inside a value (a number with spaces)."""
        text = self._pending
        limit = len(text) - _KEPT_TAIL
        candidates = [i + 1 for i, char in enumerate(text[:limit]) if char.isspace()]
        if not candidates:
            return None  # one long word: nothing to analyse, nowhere to cut
        spans = self._detector.find(text)
        for cut in reversed(candidates):
            if not any(span.start < cut < span.end for span in spans):
                return cut
        return None

    def _mask(self, segment: str) -> str:
        spans = self._detector.find(segment)
        if spans:
            self.masked = True
        return mask_text(segment, spans)
