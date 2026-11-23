"""The PII detector on Microsoft Presidio (MIT), the only file that imports Presidio, spaCy and
tldextract (spec component 15, ADR-018).

It finds four kinds of value, with four recognisers and nothing else: e-mail addresses, phone
numbers (Indian formats, plus numbers that start with `+`), Aadhaar numbers (Presidio checks the
Verhoeff checksum) and PAN numbers. It runs on the CPU, in-process, without a network:

* The language pipeline is a BLANK spaCy pipeline (`spacy.blank("en")`: a tokenizer and nothing
  else), so no model is downloaded and the detector builds in a fraction of a second. None of the
  four recognisers needs named-entity recognition or lemmas.
* Presidio's e-mail recogniser validates the domain with `tldextract`, whose default instance
  fetches the public-suffix list from the network and caches it on disk. The subclass below uses
  the list shipped inside the package instead: nothing leaves the machine and nothing is written.
* No `presidio-anonymizer`: replacing spans is `core/pii.py`.

Presidio's output is corrected where it is wrong for answers about documents (see `find`).
"""

import re
import threading
import unicodedata
from typing import Final

import phonenumbers
import spacy
import tldextract
from presidio_analyzer import AnalyzerEngine, RecognizerRegistry
from presidio_analyzer.nlp_engine import SpacyNlpEngine
from presidio_analyzer.predefined_recognizers import (
    EmailRecognizer,
    InAadhaarRecognizer,
    InPanRecognizer,
    PhoneRecognizer,
)

from app.adapters.pii.base import PiiEntity, PiiSpan

LANGUAGE: Final = "en"
DEFAULT_SCORE_THRESHOLD: Final = 0.4

_ENTITIES: Final[dict[str, PiiEntity]] = {
    "IN_AADHAAR": "AADHAAR",
    "IN_PAN": "PAN",
    "EMAIL_ADDRESS": "EMAIL",
    "PHONE_NUMBER": "PHONE",
}

# Citation markers (`[1]`, `[12]`, `[1, 2]`) end almost every sentence of an answer. Presidio's
# phone parser reads "98765 43210 [1" as one malformed number and finds nothing, so the markers are
# blanked out (with spaces of the same length: offsets stay valid) before the text is analysed.
_CITATION_MARKER: Final = re.compile(r"\[\d+(?:,\s*\d+)*\]")
# Between two digits: any white space but a plain space (no-break space, tab, line break), or `.`
_DIGIT_GAP: Final = re.compile(r"(?<=\d)(?:[^\S ]|\.)(?=\d)")
# Four or more characters in a row that are neither letters nor digits (punctuation and white space
# together, in any mix).
_SEPARATOR_RUN: Final = re.compile(r"[\W_]{4,}")
_KEPT_FROM_RUN: Final = 3
_GUID: Final = re.compile(
    r"(?<![0-9a-fA-F])[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}(?![0-9a-fA-F])"
)
# Presidio analyses windows of this many characters, each reaching `_OVERLAP` into the next, so
# a value shorter than the overlap is always whole inside one of them. Small windows matter: the
# phone parser's cost grows roughly with the square of a window, so the cost of a text is linear in
# its length only if the windows are small (a 4,000-character window of `(.(` took 5.8 s).
_WINDOW: Final = 400
_OVERLAP: Final = 200


class _BlankSpacyEngine(SpacyNlpEngine):
    """A spaCy engine whose pipeline is `spacy.blank("en")`; the stock engine would download a
    model."""

    def __init__(self) -> None:
        super().__init__(models=[{"lang_code": LANGUAGE, "model_name": "blank"}])

    def load(self) -> None:
        # Presidio infers the type of `nlp` from `self.nlp = None` in its constructor.
        self.nlp = {LANGUAGE: spacy.blank(LANGUAGE)}  # type: ignore[assignment]


class _OfflineEmailRecognizer(EmailRecognizer):
    """Presidio's e-mail recogniser with a `tldextract` that only reads the list in the package:
    no `suffix_list_urls` to fetch and no `cache_dir` to write."""

    _extract = tldextract.TLDExtract(suffix_list_urls=(), cache_dir=None)

    def validate_result(self, pattern_text: str) -> bool:
        return self._extract(pattern_text).fqdn != ""


class PresidioDetector:
    """Finds Aadhaar, PAN, e-mail and phone values. Build it once (it is the slow part) and share
    it: `find` is safe to call from several threads, one analysis at a time."""

    def __init__(self, score_threshold: float = DEFAULT_SCORE_THRESHOLD) -> None:
        self._score_threshold = score_threshold
        _warm_up_phonenumbers()
        registry = RecognizerRegistry(supported_languages=[LANGUAGE])
        registry.add_recognizer(_OfflineEmailRecognizer())
        # Regions: Indian formats. Numbers in international format (`+44 ...`) parse regardless.
        registry.add_recognizer(PhoneRecognizer(supported_regions=("IN",)))
        registry.add_recognizer(InAadhaarRecognizer())
        registry.add_recognizer(InPanRecognizer())
        self._engine = AnalyzerEngine(
            registry=registry, nlp_engine=_BlankSpacyEngine(), supported_languages=[LANGUAGE]
        )
        # The log filter, the answer masker and the question scan call `find` from the event loop
        # and from worker threads; Presidio does not promise that one engine is thread-safe. The
        # lock is re-entrant: the analyzer logs, and the log filter then calls `find` again on the
        # same thread (a plain lock would wait for itself for ever).
        self._lock = threading.RLock()
        # One analysis now, so the regular expressions and caches of Presidio and phonenumbers are
        # built before the first real request (the first call of a fresh detector took over a
        # second).
        self.find("+91 98765 43210, 2345 6789 0124, a.b@example.co.in, ABCPE1234F (020) 1234-5678")

    def find(self, text: str) -> list[PiiSpan]:
        """Every value in `text` as `PiiSpan`s, sorted by position. The text is first folded into
        a "shadow" of the same length (see `_shadow`); Presidio analyses the shadow in bounded
        windows (so a long text costs time in proportion to its length), and its results are
        corrected in two places, each for a look-alike that is common in documents:

        * A phone number must be an international number (`+...`) or an Indian mobile number: ten
          digits starting with 6, 7, 8 or 9, optionally written with a leading 0 or 91. Presidio
          also accepts `1234567890`. A ten-digit amount that starts with 6 to 9 cannot be told from
          a mobile number and is masked too: accepted, a mask over an amount is the safe error.
        * An Aadhaar-looking number inside a GUID (hex groups 8-4-4-4-12: the last twelve digits of
          a GUID can pass the Verhoeff check) is part of an identifier, not a number. Nothing else
          next to a hyphen is: `Aadhaar-553374068124` is a number.

        Nothing is skipped: an analysis that fails raises, and the callers fail closed."""
        if not text.strip():
            return []
        shadow = _shadow(text)
        guids = [(match.start(), match.end()) for match in _GUID.finditer(text)]
        found: set[PiiSpan] = set()
        for start in range(0, len(shadow), _WINDOW):
            window = shadow[start : start + _WINDOW + _OVERLAP]
            if window.strip():
                for span in self._analyse(window, start):
                    if _is_value(span, shadow, guids):
                        found.add(span)
            if start + _WINDOW + _OVERLAP >= len(shadow):
                break
        return sorted(found, key=lambda span: (span.start, span.end, span.entity))

    def _analyse(self, window: str, offset: int) -> list[PiiSpan]:
        with self._lock:
            results = self._engine.analyze(
                text=window, language=LANGUAGE, score_threshold=self._score_threshold
            )
        return [
            PiiSpan(_ENTITIES[result.entity_type], offset + result.start, offset + result.end)
            for result in results
        ]


def _warm_up_phonenumbers() -> None:
    """phonenumbers loads the metadata of a country, and compiles its patterns, the first time a
    number with its country code is parsed: one text with an odd code took over a second. Doing it
    for every region now (about 2 s, once, while the service starts) means no request pays for it,
    and a hostile text cannot choose the moment."""
    phonenumbers.PhoneMetadata.load_all()
    for region in sorted(phonenumbers.SUPPORTED_REGIONS):
        example = phonenumbers.example_number(region)
        if example is not None:
            written = phonenumbers.format_number(
                example, phonenumbers.PhoneNumberFormat.INTERNATIONAL
            )
            list(phonenumbers.PhoneNumberMatcher(written, "IN", leniency=1))


def _shadow(text: str) -> str:
    """The text as the detector reads it: the same length, so offsets stay valid.

    * Citation markers (`[1]`) are blanked: "98765 43210 [1" would be read as one malformed number.
    * Characters are folded one by one where that keeps the length: Unicode decimal digits (Hindi
      and others) become ASCII digits, NFKC folds full-width letters, digits and `@` and the
      no-break and thin spaces. Length-changing folds (ligatures) are left alone.
    * Between two digits a no-break space, tab, line break or full stop is read as a space, so
      `5533.7406.8124` and a number that wraps at a line end still group like an Aadhaar number.
    * A run of four or more characters that are neither letters nor digits (punctuation and white
      space in any mix) keeps only its last three; the others become spaces. Presidio's phone
      parser takes time in proportion to the square of such a run (2,000 `+` took 1.4 s, `(.`
      repeated 1,000 times 1.3 s). The characters next to the digits survive, so `+91`, `(+91)`
      and `(98) 765-43210` read as before.
    """
    shadow = _CITATION_MARKER.sub(lambda marker: " " * len(marker.group()), _fold(text))
    shadow = _DIGIT_GAP.sub(" ", shadow)
    return _SEPARATOR_RUN.sub(
        lambda run: " " * (len(run.group()) - _KEPT_FROM_RUN) + run.group()[-_KEPT_FROM_RUN:],
        shadow,
    )


def _fold(text: str) -> str:
    if text.isascii():
        return text
    folded: list[str] = []
    for character in text:
        if character.isascii():
            folded.append(character)
        elif unicodedata.category(character) == "Nd":
            folded.append(str(unicodedata.decimal(character)))
        else:
            normal = unicodedata.normalize("NFKC", character)
            folded.append(normal if len(normal) == 1 else character)
    return "".join(folded)


def _is_value(span: PiiSpan, shadow: str, guids: list[tuple[int, int]]) -> bool:
    if span.entity == "PHONE":
        return _is_phone_number(shadow[span.start : span.end])
    if span.entity == "AADHAAR":
        return not any(start <= span.start and span.end <= end for start, end in guids)
    return True


def _is_phone_number(value: str) -> bool:
    if value.lstrip().startswith("+"):
        return True
    digits = re.sub(r"\D", "", value)
    if len(digits) == 12 and digits.startswith("91"):
        digits = digits[2:]
    elif len(digits) == 11 and digits.startswith("0"):
        digits = digits[1:]
    return len(digits) == 10 and digits[0] in "6789"
