"""The output filter (spec components 8, 12 and 16; docs/plan/M3.md decision 2 / ADR-011).

The answer is checked *while it streams*. The filter receives the model's text in pieces and
returns only text that is **settled**: text that no later piece can change. Anything that might
still become something forbidden is held back until it is clear:

* a markdown image `![alt](url)` or `![alt][ref]` (removed whole),
* a markdown link `[label](target)` or `[label][ref]` (the label stays, the target goes), a bare
  URL (`http://`, `https://`, `ftp://`, `www.`; removed), a reference definition `[x]: target`
  at the start of a line (kept as text, but no longer a definition),
* any other `](`: a space is put between the two characters, so whatever the target looks like
  (too long to parse, split over lines) the markdown renderer cannot form a link or image from it,
* every removal leaves a space, not nothing, so removing one construct can never join the text
  around it into another (`ht<b>tp://x`, `ht[9]tp://x`, `<[9]img src=x>`),
* an HTML tag `<...>` (the tag goes, the text between tags stays),
* a citation `[n]` or `[1, 2]` whose number is not a retrieved chunk (removed; a list keeps its
  valid numbers; digits of any script are written back as `[n]`),
* a prefix of the per-request canary (the full canary anywhere is a leak, see below).

Result: the same text gives the same output however it is cut into pieces, one character at a time
included (property tests feed it every way). That works because the scanner commits to a decision
at a position only when the characters it needs are there; every construct has a bounded look-ahead
(a label 200 characters, a target or a bare address 2,048, a tag 1,000), so a held-back tail is
always short.

At the end `finish()` flushes the held-back text and judges the answer as a whole:

* the canary anywhere in the raw text, also spaced out or with punctuation between its characters,
  is `CANARY_LEAKED`. When the canary shows up while streaming, nothing of it (and nothing after
  it) is ever emitted;
* an answer with no valid citation that is not the fixed "not found" message is `NO_CITATION`
  (the caller turns it into `error answer_blocked`).

Invisible characters are stripped from the model's text first, so they cannot split a canary, a
URL or a tag. The filter never raises on model output and never logs it.
"""

import re
from collections.abc import Collection
from dataclasses import dataclass
from enum import StrEnum
from typing import Final

from app.core.citations import is_marker_body, parse_marker_body
from app.core.fallback import is_not_found_answer
from app.core.neutralize import strip_invisible

LABEL_MAX = 200  # the text inside [...]
TARGET_MAX = 2_048  # the text inside (...)
TAG_MAX = 1_000  # an HTML tag, from < to >

URL_PREFIXES: Final = ("http://", "https://", "ftp://", "www.")
_TRAILING_PUNCTUATION = ".,;:!?)]}'\"*_~"
_LINK_TARGET = re.compile(r"""\s*(?:<[^<>]*>|[^\s<>]*)(?:\s+(?:"[^"]*"|'[^']*'))?\s*""")
_ASCII_LOWER = {code: code + 32 for code in range(ord("A"), ord("Z") + 1)}
_NOT_ALNUM = re.compile(r"[^0-9a-z]")
_LABEL_END = re.compile(r"[\]\n\[]")  # what ends the text inside [...]
_TARGET_END = re.compile(r"[)\n]")  # what ends the text inside (...)
_ADDRESS_END = re.compile(r"[\s<>]")  # what ends a bare URL

# What a removed construct is replaced with. Never nothing: with nothing, the text on both sides
# would join, and `ht<b>tp://x`, `ht[9]tp://x` or `<[9]img src=x>` would turn back into an address
# or a tag after the filter has looked at them. A space joins nothing.
SEPARATOR = " "

IMAGE_REMOVED = "image_removed"
HTML_REMOVED = "html_removed"
LINK_REMOVED = "link_removed"
CITATION_REMOVED = "citation_removed"


class Verdict(StrEnum):
    OK = "ok"
    NO_CITATION = "no_citation"
    CANARY_LEAKED = "canary_leaked"


@dataclass(frozen=True, slots=True)
class _Match:
    consumed: int
    text: str
    leak: bool = False


@dataclass(frozen=True, slots=True)
class _Bracket:
    kind: str  # "citation" | "link" | "refdef" | "plain"
    consumed: int
    label: str
    has_target: bool = False  # `(...)` or `[ref]` was consumed with it
    break_after: bool = False  # a `(` follows: a space keeps `](` from ever forming a link


class _NeedMore:
    """The text so far may still turn into a construct: wait for more."""


NEED_MORE: Final = _NeedMore()
_Outcome = _Match | _NeedMore | None


def _ascii_lower(text: str) -> str:
    return text.translate(_ASCII_LOWER)


def _advance_line(spaces: int | None, text: str) -> int | None:
    """Tracks whether only spaces precede the cursor on its line (None: something else does)."""
    for character in text:
        if character == "\n":
            spaces = 0
        elif spaces is not None:
            spaces = spaces + 1 if character == " " else None
    return spaces


class OutputFilter:
    def __init__(
        self, *, canary: str, valid_citations: Collection[int], require_citation: bool = True
    ) -> None:
        # `require_citation=False` is for fixed replies that have no documents to cite (identity,
        # help, a refusal): everything else the filter does stays.
        self._require_citation = require_citation
        self._canary = canary
        self._canary_lower = _ascii_lower(canary)
        self._valid = frozenset(valid_citations)
        first = self._canary_lower[:1]
        self._trigger = re.compile("[" + re.escape("[]!<hHfFwW" + first + first.upper()) + "]")
        self._pending = ""
        self._line_spaces: int | None = 0  # the state at the start of `_pending`
        self._raw: list[str] = []
        self._emitted: list[str] = []
        self._cited: list[int] = []
        self._flags: set[str] = set()
        self._leaked = False
        self._finished = False
        self._verdict: Verdict | None = None

    # ---- what the caller reads ----------------------------------------------------------------

    @property
    def leaked(self) -> bool:
        """True as soon as the canary was seen in the stream (stop reading the model)."""
        return self._leaked

    @property
    def cited(self) -> list[int]:
        """The valid chunk numbers cited so far, in order of first citation."""
        return list(self._cited)

    @property
    def sanitized(self) -> frozenset[str]:
        """What was removed or changed: `image_removed`, `html_removed`, `link_removed`,
        `citation_removed`."""
        return frozenset(self._flags)

    @property
    def output(self) -> str:
        """Everything emitted so far."""
        return "".join(self._emitted)

    @property
    def verdict(self) -> Verdict:
        if self._verdict is None:
            raise RuntimeError("finish() has not been called")
        return self._verdict

    # ---- the stream ---------------------------------------------------------------------------

    def feed(self, text: str) -> str:
        """Takes the next piece of the model's text; returns the part that is now settled."""
        if self._leaked or self._finished:
            return ""
        cleaned = strip_invisible(text)
        if not cleaned:
            return ""
        self._raw.append(cleaned)
        self._pending += cleaned
        return self._drain(final=False)

    def finish(self) -> str:
        """The end of the answer: flushes what was held back and sets the verdict. The returned
        text is only meant to be shown when the verdict is `OK`."""
        if self._finished:
            return ""
        self._finished = True
        tail = "" if self._leaked else self._drain(final=True)
        if self._leaked or self._canary_in(self._raw_text()) or self._canary_in(self.output):
            self._leaked = True
            self._verdict = Verdict.CANARY_LEAKED
            return ""
        if self._cited or not self._require_citation or is_not_found_answer(self.output):
            self._verdict = Verdict.OK
            return tail
        self._verdict = Verdict.NO_CITATION
        return tail

    # ---- the scanner --------------------------------------------------------------------------

    def _drain(self, *, final: bool) -> str:
        out, consumed, spaces = self._scan(self._pending, final=final, spaces=self._line_spaces)
        self._pending = "" if self._leaked else self._pending[consumed:]
        self._line_spaces = spaces
        emitted = "".join(out)
        self._emitted.append(emitted)
        return emitted

    def _scan(
        self, buffer: str, *, final: bool, spaces: int | None
    ) -> tuple[list[str], int, int | None]:
        """Decides left to right; stops at the first position that needs more text."""
        out: list[str] = []
        size = len(buffer)
        i = 0
        while i < size:
            trigger = self._trigger.search(buffer, i)
            end = trigger.start() if trigger else size
            if end > i:  # a run of ordinary characters
                run = buffer[i:end]
                out.append(run)
                spaces = _advance_line(spaces, run)
                i = end
                continue
            outcome = self._match(buffer, i, final, spaces is not None and spaces <= 3)
            if isinstance(outcome, _NeedMore):
                break
            if outcome is None:
                out.append(buffer[i])
                spaces = _advance_line(spaces, buffer[i])
                i += 1
                continue
            if outcome.leak:
                self._leaked = True
                break
            out.append(outcome.text)
            spaces = _advance_line(spaces, outcome.text)  # the line as it will be shown
            i += outcome.consumed
            if self._leaked:  # the canary showed up inside a link label
                break
        return out, i, spaces

    def _match(self, buffer: str, i: int, final: bool, line_start: bool) -> _Outcome:
        canary = self._match_canary(buffer, i, final)
        if canary is not None:
            return canary
        character = buffer[i]
        if character == "[":
            return self._match_bracket(buffer, i, final, line_start)
        if character == "]":
            return self._match_closing_bracket(buffer, i, final)
        if character == "!":
            return self._match_image(buffer, i, final)
        if character == "<":
            return self._match_tag(buffer, i, final)
        return self._match_url(buffer, i, final)

    # ---- the canary ---------------------------------------------------------------------------

    def _match_canary(self, buffer: str, i: int, final: bool) -> _Outcome:
        if _ascii_lower(buffer[i]) != self._canary_lower[0]:
            return None
        size = len(self._canary_lower)
        seen = _ascii_lower(buffer[i : i + size])
        if len(seen) == size:
            return _Match(size, "", leak=True) if seen == self._canary_lower else None
        if self._canary_lower.startswith(seen):
            return None if final else NEED_MORE
        return None

    def _raw_text(self) -> str:
        return "".join(self._raw)

    def _canary_in(self, raw: str) -> bool:
        lowered = _ascii_lower(raw)
        if self._canary_lower in lowered:
            return True
        # Spaced out, hyphenated or otherwise punctuated: only the letters and digits are compared.
        return _NOT_ALNUM.sub("", self._canary_lower) in _NOT_ALNUM.sub("", lowered)

    # ---- bare URLs ----------------------------------------------------------------------------

    def _match_url(self, buffer: str, i: int, final: bool) -> _Outcome:
        size = len(buffer)
        window = _ascii_lower(buffer[i : i + 8])
        for prefix in URL_PREFIXES:
            head = window[: len(prefix)]
            if head == prefix:
                body_start = i + len(prefix)
                window_end = body_start + TARGET_MAX + 1  # an address is read up to this long
                end = _ADDRESS_END.search(buffer, body_start, window_end)
                if end:
                    j = end.start()
                elif size >= window_end:
                    j = body_start + TARGET_MAX  # longer than any address: the rest stays text
                elif final:
                    j = size
                else:
                    return NEED_MORE  # the address may go on
                while j > body_start and buffer[j - 1] in _TRAILING_PUNCTUATION:
                    j -= 1
                if j == body_start:
                    return None  # "www." or "http://" with nothing after it is just text
                self._flags.add(LINK_REMOVED)
                return _Match(j - i, SEPARATOR)
            if len(head) < len(prefix) and prefix.startswith(head):
                return None if final else NEED_MORE  # the text ends inside the prefix
        return None

    # ---- HTML ---------------------------------------------------------------------------------

    def _match_tag(self, buffer: str, i: int, final: bool) -> _Outcome:
        size = len(buffer)
        if i + 1 >= size:
            return None if final else NEED_MORE
        following = buffer[i + 1]
        if not (following in "/!?" or (following.isascii() and following.isalpha())):
            return None  # "a < b", "x<5": not a tag
        close = buffer.find(">", i + 2, i + 1 + TAG_MAX)
        if close == -1:
            if size < i + 1 + TAG_MAX and not final:
                return NEED_MORE
            # No end within reach: only the opening bracket goes, so no tag can ever form.
            self._flags.add(HTML_REMOVED)
            return _Match(1, SEPARATOR)
        self._flags.add(HTML_REMOVED)
        return _Match(close + 1 - i, SEPARATOR)

    # ---- images, links, citations -------------------------------------------------------------

    def _match_image(self, buffer: str, i: int, final: bool) -> _Outcome:
        if i + 1 >= len(buffer):
            return None if final else NEED_MORE
        if buffer[i + 1] != "[":
            return None
        bracket = self._parse_bracket(buffer, i + 1, final, line_start=False, image=True)
        if isinstance(bracket, _NeedMore):
            return NEED_MORE
        if bracket is None or not bracket.has_target:
            return None  # "![x]" with nothing after it cannot render as an image
        self._flags.add(IMAGE_REMOVED)
        return _Match(1 + bracket.consumed, SEPARATOR)

    def _match_closing_bracket(self, buffer: str, i: int, final: bool) -> _Outcome:
        """A `]` that no construct above consumed. `](` is how markdown writes an inline link or
        image, so a space goes between them: whatever the target looks like (too long, split over
        lines, an odd scheme), no `](` ever leaves the filter and no link or image can form."""
        if i + 1 >= len(buffer):
            return None if final else NEED_MORE
        # `]:` is how a link reference definition starts; wherever it ends up on a line once other
        # text has been removed, a space after the bracket keeps it from being one.
        return _Match(1, "] ") if buffer[i + 1] in "(:" else None

    def _match_bracket(self, buffer: str, i: int, final: bool, line_start: bool) -> _Outcome:
        bracket = self._parse_bracket(buffer, i, final, line_start=line_start, image=False)
        if isinstance(bracket, _NeedMore):
            return NEED_MORE
        if bracket is None or bracket.kind == "plain":
            return None
        if bracket.kind == "citation":
            cited = self._citation(bracket.label)
            text = cited + (SEPARATOR if bracket.break_after else "") if cited else SEPARATOR
        elif bracket.kind == "refdef":
            inner = (
                self._citation(bracket.label)
                if is_marker_body(bracket.label)
                else f"[{self._scan_fragment(bracket.label)}]"
            )
            text = f"{inner} :"  # a space after "]" stops it from being a definition
        else:  # a link: the label stays, the target goes
            self._flags.add(LINK_REMOVED)
            text = SEPARATOR + self._scan_fragment(bracket.label) + SEPARATOR
        return _Match(bracket.consumed, text)

    def _parse_bracket(
        self, buffer: str, i: int, final: bool, *, line_start: bool, image: bool
    ) -> _Bracket | _NeedMore | None:
        """What the `[` at `i` starts: a citation, a link, a definition or plain text."""
        size = len(buffer)
        end = self._end_of_label(buffer, i + 1, final)
        if end is None or isinstance(end, _NeedMore):
            return end
        label = buffer[i + 1 : end]
        is_citation = is_marker_body(label)
        after = end + 1
        plain = _Bracket("citation" if is_citation else "plain", after - i, label)
        if after >= size:
            return plain if final else NEED_MORE
        following = buffer[after]

        if following == "(":
            length = self._link_target_length(buffer, after, final)
            if isinstance(length, _NeedMore):
                return NEED_MORE
            if length is None:
                return _Bracket(plain.kind, plain.consumed, label, break_after=True)
            # A citation that swallowed its `(target)` is written as `[n]`: if another `(` follows,
            # the output would read `[n](...)` again, a link made of the filter's own leftovers.
            # So a space always follows it (`break_after`).
            return _Bracket(
                "citation" if is_citation else "link",
                after + length - i,
                label,
                True,
                break_after=is_citation,
            )
        if following == "[":
            ref = self._reference_length(buffer, after, final)
            if isinstance(ref, _NeedMore):
                return NEED_MORE
            if ref is None:
                return plain
            if is_citation and not image:
                return plain  # "[1][2]" is two citations, not a reference link
            return _Bracket("link", after + ref - i, label, True)
        # A definition wherever markdown can start one. A citation label is the case that matters:
        # "[1]: //host/x" after a quote or list marker ("> ", "- ", "1. ") is still a definition to
        # a CommonMark renderer, and a later "[1]" or "![1]" then links to it. Other labels are
        # caught by `_match_closing_bracket` ("]:" gets a space).
        if following == ":" and not image and (line_start or is_citation):
            return _Bracket("refdef", after + 1 - i, label)
        return plain

    @staticmethod
    def _end_of_label(buffer: str, start: int, final: bool) -> int | _NeedMore | None:
        """Where the `]` closing a label that starts at `start` is; None when this is not a label
        (a newline or another `[` first, or longer than `LABEL_MAX`)."""
        window_end = start + LABEL_MAX + 1
        found = _LABEL_END.search(buffer, start, window_end)
        if found is None:
            return None if final or len(buffer) >= window_end else NEED_MORE
        return found.start() if buffer[found.start()] == "]" else None

    def _link_target_length(self, buffer: str, start: int, final: bool) -> int | _NeedMore | None:
        """Length of `(...)` at `start` when it is a markdown link target; None when it is not."""
        window_end = start + 1 + TARGET_MAX + 1
        found = _TARGET_END.search(buffer, start + 1, window_end)
        if found is None:
            return None if final or len(buffer) >= window_end else NEED_MORE
        end = found.start()
        if buffer[end] != ")":
            return None
        inner = buffer[start + 1 : end]
        return end + 1 - start if _LINK_TARGET.fullmatch(inner) else None

    def _reference_length(self, buffer: str, start: int, final: bool) -> int | _NeedMore | None:
        """Length of the `[ref]` of a reference-style link at `start`."""
        end = self._end_of_label(buffer, start + 1, final)
        if end is None or isinstance(end, _NeedMore):
            return end
        return end + 1 - start

    def _citation(self, body: str) -> str:
        kept: list[int] = []
        for number in parse_marker_body(body):
            if number not in self._valid:
                self._flags.add(CITATION_REMOVED)
            elif number not in kept:
                kept.append(number)
                if number not in self._cited:
                    self._cited.append(number)
        return "".join(f"[{number}]" for number in kept)

    def _scan_fragment(self, text: str) -> str:
        """The label of a link, filtered like any other text (it may hold a URL or the canary)."""
        out, _, _ = self._scan(text, final=True, spaces=None)
        return "".join(out)
