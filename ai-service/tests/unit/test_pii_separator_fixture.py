"""The separators the browser steps over when it hides a citation marker come from the detector
(ADR-023, threat model OH-1 and E70).

`frontend/src/app/shared/markdown/pii-separators.json` lists every character, other than a letter or
an ASCII digit, that the PII detector reads as part of a phone or Aadhaar number when it stands
between groups of digits. The browser must not show two groups the masker saw apart as one number
once a `[n]` marker between them is hidden, so its rule (`answer-html.ts`) is tested against that
file (`answer-html.spec.ts`). This module keeps the file true:

* always: every listed character is still read by the real detector (the list holds nothing false);
* opt in, `DOCUMIND_SWEEP_SEPARATORS=1`: the whole range is scanned again and must give exactly the
  listed characters (the list holds nothing missing). It takes under a minute. Run it after
  upgrading `presidio-analyzer` or `phonenumbers`, and put the new list in the file.
"""

import json
import os
import unicodedata
from collections.abc import Iterator
from pathlib import Path

import pytest

from app.adapters.pii.presidio_detector import PresidioDetector

FIXTURE = (
    Path(__file__).resolve().parents[3]
    / "frontend"
    / "src"
    / "app"
    / "shared"
    / "markdown"
    / "pii-separators.json"
)

# The shapes the scan uses: a mobile number, the same with a doubled separator, an Aadhaar number
# and an international number. A character is a separator when any of them is read as a number.
SHAPES = (
    "Phone 98765{c}43210 ok.",
    "Phone 98765{c}{c}43210 ok.",
    "Aadhaar 2345{c}6789{c}0124 ok.",
    "Phone +91{c}98765{c}43210 ok.",
)
NUMBERS = ("PHONE", "AADHAAR")
# Letters are never separators, and a scan of every CJK and Hangul letter would only cost time.
LETTERS = frozenset({"Lu", "Ll", "Lt", "Lo"})
RANGES = ((0x20, 0x10000), (0x1D000, 0x1FA00), (0xE0000, 0xE0200))


@pytest.fixture(scope="module")
def detector() -> PresidioDetector:
    return PresidioDetector()


def listed() -> list[int]:
    data = json.loads(FIXTURE.read_text(encoding="utf-8"))
    return [int(code_point) for code_point in data["separators"]]


def is_read_as_part_of_a_number(detector: PresidioDetector, character: str) -> bool:
    return any(
        span.entity in NUMBERS
        for shape in SHAPES
        for span in detector.find(shape.format(c=character))
    )


def candidates() -> Iterator[int]:
    for start, stop in RANGES:
        for code_point in range(start, stop):
            if 0xD800 <= code_point < 0xE000 or 0x30 <= code_point <= 0x39:
                continue
            category = unicodedata.category(chr(code_point))
            if category in LETTERS or category == "Cn":
                continue
            yield code_point


def test_the_list_is_sorted_and_holds_no_letter_and_no_ascii_digit() -> None:
    code_points = listed()

    assert code_points == sorted(set(code_points))
    assert len(code_points) > 100
    for code_point in code_points:
        assert not (0x30 <= code_point <= 0x39)
        assert unicodedata.category(chr(code_point)) not in LETTERS


def test_every_listed_character_is_still_read_by_the_detector_as_part_of_a_number(
    detector: PresidioDetector,
) -> None:
    not_read = [
        f"U+{code_point:04X}"
        for code_point in listed()
        if not is_read_as_part_of_a_number(detector, chr(code_point))
    ]

    assert not_read == []


@pytest.mark.skipif(
    os.environ.get("DOCUMIND_SWEEP_SEPARATORS") != "1",
    reason="set DOCUMIND_SWEEP_SEPARATORS=1 (under a minute) after upgrading presidio-analyzer",
)
def test_the_list_holds_every_separator_of_the_whole_range(detector: PresidioDetector) -> None:
    found = [
        code_point
        for code_point in candidates()
        if is_read_as_part_of_a_number(detector, chr(code_point))
    ]

    assert found == listed()
