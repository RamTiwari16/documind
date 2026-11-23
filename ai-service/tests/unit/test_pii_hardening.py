"""PII hardening after review round 1 (F1 to F4): time budget, GUID narrowing, normalisation,
re-entrancy. The real detector is used (it runs locally and offline).

* F1: quadratic phone parsing. A question of 2,000 `+` took 1.4 s; every path that analyses text
  (find, mask, the stream masker, the memory rules, the log filter) must stay linear.
* F2: only a real GUID (hex groups 8-4-4-4-12) makes an Aadhaar-looking tail a non-number.
* F3: look-alike digits, separators and an `@` are folded in the text that is analysed.
* F4: the detector's lock is re-entrant, because the log filter can call `find` again while
  `find` is logging.
"""

import logging
import threading
import time

import pytest

from app.adapters.pii.presidio_detector import PresidioDetector
from app.core.memory_rules import decide_memory
from app.core.pii import PiiStreamMasker, mask
from app.logging_config import configure_logging
from tests.pii_helpers import (
    aadhaar_number,
    no_network,  # noqa: F401  (autouse: nothing in this module may use the network)
    placeholder,
    spaced,
)

# A generous budget: the measured cost was 1.1 s (2,000) and 3.9 s (4,000); linear is a few ms.
BUDGET_SECONDS = 0.25

PATHOLOGICAL = {
    "plus 2000": "+" * 2000,
    "plus 4000": "+" * 4000,
    "paren 2000": "(" * 2000,
    "paren 4000": "(" * 4000,
    "paren plus 2000": "(+" * 1000,
    "paren plus 4000": "(+" * 2000,
    "plus space 2000": "+ " * 1000,
    "plus digit 2000": "+1" * 1000,
    "paren digit 2000": "(1" * 1000,
    "plus paren mix": "+(" * 1000 + "+" * 500,
}


@pytest.fixture(scope="module")
def detector() -> PresidioDetector:
    return PresidioDetector()


def took(seconds_limit: float, action) -> None:  # type: ignore[no-untyped-def]
    started = time.perf_counter()
    action()
    elapsed = time.perf_counter() - started
    assert elapsed < seconds_limit, f"took {elapsed:.2f} s"


# ---- F1: linear time ----------------------------------------------------------------------------


@pytest.mark.parametrize("name", sorted(PATHOLOGICAL))
def test_find_is_fast_on_runs_of_plus_and_parenthesis(
    detector: PresidioDetector, name: str
) -> None:
    text = PATHOLOGICAL[name]

    took(BUDGET_SECONDS, lambda: detector.find(text))


@pytest.mark.parametrize("name", sorted(PATHOLOGICAL))
def test_mask_is_fast_on_runs_of_plus_and_parenthesis(
    detector: PresidioDetector, name: str
) -> None:
    text = PATHOLOGICAL[name]

    took(BUDGET_SECONDS, lambda: mask(text, detector))


@pytest.mark.parametrize("name", ["plus 4000", "paren plus 4000", "plus paren mix"])
def test_the_stream_masker_is_fast_on_runs_of_plus_and_parenthesis(
    detector: PresidioDetector, name: str
) -> None:
    text = PATHOLOGICAL[name]

    def run() -> None:
        masker = PiiStreamMasker(detector)
        for start in range(0, len(text), 50):
            masker.feed(text[start : start + 50])
        masker.finish()

    took(BUDGET_SECONDS * 4, run)  # many pieces: each long run is re-checked as the text grows


@pytest.mark.parametrize("name", ["plus 4000", "paren plus 2000"])
def test_the_memory_rules_are_fast_on_runs_of_plus_and_parenthesis(
    detector: PresidioDetector, name: str
) -> None:
    question = "Remember " + PATHOLOGICAL[name]

    took(
        BUDGET_SECONDS,
        lambda: decide_memory(question=question, proposed="", existing=(), pii=detector),
    )


def test_the_log_filter_is_fast_on_runs_of_plus(detector: PresidioDetector) -> None:
    import io

    stream = io.StringIO()
    configure_logging("INFO", detector)
    root = logging.getLogger()
    handler = root.handlers[0]
    assert isinstance(handler, logging.StreamHandler)
    handler.setStream(stream)
    try:
        took(BUDGET_SECONDS, lambda: logging.getLogger("documind.test").info("x %s", "+" * 4000))
    finally:
        root.handlers[:] = []


def test_a_value_after_a_long_run_of_plus_is_still_found(detector: PresidioDetector) -> None:
    text = "+" * 3000 + " call +91 98765 43210 now"

    result = mask(text, detector)

    assert "98765 43210" not in result
    assert placeholder("PHONE") in result


def test_a_value_in_the_second_window_of_a_long_text_is_found(detector: PresidioDetector) -> None:
    number = spaced(aadhaar_number("23456789012"))
    text = "plain words and more words. " * 400 + f"Aadhaar {number} end"

    assert mask(text, detector).count(placeholder("AADHAAR")) == 1


def test_a_value_across_the_window_boundary_is_still_masked(detector: PresidioDetector) -> None:
    number = spaced(aadhaar_number("23456789012"))
    for offset in range(3990, 4010):
        text = "a " * (offset // 2) + number + " tail"

        assert number not in mask(text, detector), offset


def test_a_very_long_text_is_analysed_in_linear_time(detector: PresidioDetector) -> None:
    text = "ordinary words, nothing else. " * 2000  # 60,000 characters

    took(5.0, lambda: detector.find(text))


# ---- F2: only a real GUID hides an Aadhaar-looking tail -----------------------------------------

NUMBER = aadhaar_number("55337406812")  # 5533 7406 8124


@pytest.mark.parametrize(
    "template",
    [
        "Aadhaar-{plain}",
        "Aadhaar-{spaced}",
        "UID-{spaced} end",
        "Aadhaar: {spaced}-A",
        "uid-{plain}",
        "{spaced}-A",
    ],
)
def test_an_aadhaar_number_next_to_a_hyphen_is_still_masked(
    detector: PresidioDetector, template: str
) -> None:
    text = template.format(plain=NUMBER, spaced=spaced(NUMBER))

    shown = mask(text, detector)

    assert placeholder("AADHAAR") in shown
    assert NUMBER not in shown.replace(" ", "")


@pytest.mark.parametrize(
    "guid",
    [
        "123e4567-e89b-12d3-a456-426614174000",
        "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        "550e8400-e29b-41d4-a716-446655440000",
        "550E8400-E29B-41D4-A716-446655440000",
    ],
)
def test_the_tail_of_a_guid_is_still_not_an_aadhaar_number(
    detector: PresidioDetector, guid: str
) -> None:
    assert detector.find(f"id {guid} done") == []
    assert detector.find(guid) == []


def test_a_hyphenated_word_is_not_a_guid(detector: PresidioDetector) -> None:
    # Eight, four, four, four and then twelve digits, but written with a letter prefix: not a GUID.
    text = f"ref-{NUMBER}"

    assert placeholder("AADHAAR") in mask(text, detector)


# ---- F3: the text is normalised before it is analysed -------------------------------------------

DEVANAGARI = str.maketrans("0123456789", "".join(chr(0x0966 + n) for n in range(10)))
FULLWIDTH = str.maketrans("0123456789", "".join(chr(0xFF10 + n) for n in range(10)))


@pytest.mark.parametrize("separator", [chr(0xA0), chr(9), chr(10), ".", chr(0x2009)])
def test_an_aadhaar_number_grouped_by_other_separators_is_masked(
    detector: PresidioDetector, separator: str
) -> None:
    written = separator.join((NUMBER[:4], NUMBER[4:8], NUMBER[8:]))

    assert placeholder("AADHAAR") in mask(f"Aadhaar {written} end", detector)


def test_devanagari_digits_are_read_as_digits(detector: PresidioDetector) -> None:
    written = spaced(NUMBER).translate(DEVANAGARI)

    shown = mask(f"आधार {written} है", detector)

    assert placeholder("AADHAAR") in shown
    assert written not in shown


def test_full_width_digits_are_read_as_digits(detector: PresidioDetector) -> None:
    written = spaced(NUMBER).translate(FULLWIDTH)

    assert placeholder("AADHAAR") in mask(f"Aadhaar {written} end", detector)


def test_devanagari_digits_in_a_phone_number_are_masked(detector: PresidioDetector) -> None:
    written = "+91 98765 43210".translate(DEVANAGARI)

    assert placeholder("PHONE") in mask(f"फ़ोन {written}", detector)


def test_a_full_width_at_sign_in_an_address_is_masked(detector: PresidioDetector) -> None:
    written = "ram.t" + chr(0xFF20) + "example.co.in"

    shown = mask(f"mail {written} now", detector)

    assert placeholder("EMAIL") in shown
    assert "example.co.in" not in shown


def test_masking_replaces_the_original_characters_not_the_folded_ones(
    detector: PresidioDetector,
) -> None:
    written = spaced(NUMBER).translate(FULLWIDTH)

    assert mask(f"A {written} B", detector) == f"A {placeholder('AADHAAR')} B"


def test_folding_keeps_every_offset(detector: PresidioDetector) -> None:
    text = chr(0xA0) * 3 + "Aadhaar " + spaced(NUMBER).translate(FULLWIDTH) + chr(10) + chr(0xA0)

    [span] = detector.find(text)

    assert text[span.start : span.end] == spaced(NUMBER).translate(FULLWIDTH)


@pytest.mark.parametrize(
    "text",
    ["Rs. 12,34,567.00", "v1.2.3", "3.14159265", "20.11.2026", "page 12.\n34 items", "1.5\n2.5"],
)
def test_the_folding_does_not_turn_ordinary_numbers_into_pii(
    detector: PresidioDetector, text: str
) -> None:
    assert detector.find(text) == []


# ---- F4: re-entrancy ----------------------------------------------------------------------------


def test_the_detector_can_log_while_it_works_without_hanging(
    detector: PresidioDetector, monkeypatch: pytest.MonkeyPatch
) -> None:
    """The analyzer logs at WARNING during `find`; with the log filter installed the filter calls
    `find` again on the same thread. A plain lock would wait for itself for ever."""
    configure_logging("INFO", detector)
    engine = detector._engine
    original = engine.analyze

    def noisy(*args: object, **kwargs: object):  # type: ignore[no-untyped-def]
        logging.getLogger("presidio-analyzer").warning("analysing, a value like %s", "ram@x.in")
        return original(*args, **kwargs)

    monkeypatch.setattr(engine, "analyze", noisy)
    outcome: list[object] = []

    def run() -> None:
        outcome.append(detector.find("call 98765 43210"))

    worker = threading.Thread(target=run, daemon=True)
    worker.start()
    worker.join(timeout=10)
    logging.getLogger().handlers[:] = []

    assert not worker.is_alive(), "find() deadlocked while the log filter re-entered it"
    assert outcome
    assert len(outcome[0]) == 1  # type: ignore[arg-type]


# ---- F1 (round 2): the cost is linear whatever the separators are -------------------------------
# Round 1 blanked runs of `+` and `(` only. Presidio's phone parser is quadratic in the length of a
# window whose characters are all separators, so ANY run of punctuation or white space must be
# shortened, and the windows must be small. Measured before the fix: "(." x 1,000 = 1.25 s,
# "(.(" x 1,333 = 6.3 s.

SEPARATOR_UNITS = [
    "(.",
    "(,",
    "(;",
    "(:",
    "(.(",
    "- ",
    ". ",
    " ( ",
    ")(",
    "+.",
    "-(",
    ". (",
    "-+ (",
]
SEPARATOR_BUDGET_SECONDS = 0.25


def repeated(unit: str, length: int) -> str:
    return (unit * (length // len(unit) + 1))[:length]


@pytest.mark.parametrize("unit", SEPARATOR_UNITS)
@pytest.mark.parametrize("length", [2000, 4000])
def test_find_is_fast_on_any_repeated_separator(
    detector: PresidioDetector, unit: str, length: int
) -> None:
    text = repeated(unit, length)

    took(SEPARATOR_BUDGET_SECONDS, lambda: detector.find(text))


@pytest.mark.parametrize("unit", SEPARATOR_UNITS)
def test_mask_is_fast_on_any_repeated_separator(detector: PresidioDetector, unit: str) -> None:
    text = repeated(unit, 4000)

    took(SEPARATOR_BUDGET_SECONDS, lambda: mask(text, detector))


@pytest.mark.parametrize("unit", ["(.", "(;", "(.(", "- ", " ( "])
def test_the_stream_masker_is_fast_on_any_repeated_separator(
    detector: PresidioDetector, unit: str
) -> None:
    text = repeated(unit, 4000)

    def run() -> None:
        masker = PiiStreamMasker(detector)
        for start in range(0, len(text), 50):
            masker.feed(text[start : start + 50])
        masker.finish()

    took(SEPARATOR_BUDGET_SECONDS * 6, run)


@pytest.mark.parametrize("unit", ["(.", "(,", "(.(", " ( "])
def test_the_memory_rules_are_fast_on_any_repeated_separator(
    detector: PresidioDetector, unit: str
) -> None:
    question = "Remember " + repeated(unit, 2000)

    took(
        SEPARATOR_BUDGET_SECONDS,
        lambda: decide_memory(question=question, proposed="", existing=(), pii=detector),
    )


def test_cost_grows_in_proportion_to_length_not_to_its_square(detector: PresidioDetector) -> None:
    def cost(length: int) -> float:
        text = repeated("(.(", length)
        started = time.perf_counter()
        detector.find(text)
        return time.perf_counter() - started

    cost(400)  # warm up
    short, long = min(cost(400) for _ in range(3)), min(cost(4000) for _ in range(3))

    assert long < max(short, 0.001) * 25  # ten times the text: about ten times the time, not 100


def one_run(detector: PresidioDetector, text: str) -> float:
    started = time.perf_counter()
    detector.find(text)
    return time.perf_counter() - started


def test_a_seeded_fuzz_over_separators_and_digits_is_always_fast(
    detector: PresidioDetector,
) -> None:
    import random

    rng = random.Random(20261123)
    alphabet = "+().- 0123456789,;:"
    worst = 0.0
    for _ in range(200):
        text = "".join(rng.choice(alphabet) for _ in range(2000))
        elapsed = one_run(detector, text)
        if elapsed >= SEPARATOR_BUDGET_SECONDS:
            # A one-off cost (a garbage collection, a cache filled for the first time) is not
            # what is under test: a quadratic text is slow EVERY time, so take the better of two.
            elapsed = min(elapsed, one_run(detector, text))
        worst = max(worst, elapsed)

    assert worst < SEPARATOR_BUDGET_SECONDS, f"the slowest of 200 samples took {worst:.2f} s"


@pytest.mark.parametrize(
    "text",
    [
        "+++91 98765 43210",
        "(((+91) 98765 43210",
        "+91 (98) 765-43210",
        "98765 43210 [1]",
        "call ((( +91 98765 43210",
        "x . . . . . . 98765 43210",
        "x ........ +91 98765 43210",
    ],
)
def test_a_phone_number_behind_or_inside_separators_is_still_masked(
    detector: PresidioDetector, text: str
) -> None:
    shown = mask(text, detector)

    assert placeholder("PHONE") in shown, shown
    assert "98765" not in shown.replace("(98)", "")


def test_a_value_after_a_long_run_of_mixed_separators_is_still_found(
    detector: PresidioDetector,
) -> None:
    text = "(.(" * 1500 + " Aadhaar " + spaced(aadhaar_number("23456789012")) + " end"

    assert placeholder("AADHAAR") in mask(text, detector)


def test_a_value_is_found_at_every_offset_across_the_window_boundaries(
    detector: PresidioDetector,
) -> None:
    from app.adapters.pii import presidio_detector as module

    number = spaced(aadhaar_number("23456789012"))
    window = module._WINDOW
    for boundary in (window, 2 * window):
        for offset in range(boundary - 30, boundary + 30, 3):
            text = "ab " * (offset // 3) + number + " tail"

            assert number not in mask(text, detector), (boundary, offset)


def test_the_windows_are_small_and_overlap_more_than_any_value_is_long() -> None:
    from app.adapters.pii import presidio_detector as module

    assert 300 <= module._WINDOW <= 600
    assert module._OVERLAP >= 200


# ---- B: the stream masker does not cut a number at a line break ---------------------------------

LINE_BREAK_TEXTS = [
    "Phone: 98765\n43210. Done here.",
    "Aadhaar 2345\n6789 0124 is on file.",
    "Call 98765\r\n43210 now. Then wait",
]


@pytest.mark.parametrize("text", LINE_BREAK_TEXTS)
def test_a_number_that_wraps_at_a_line_break_is_masked_whatever_the_chunking(
    detector: PresidioDetector, text: str
) -> None:
    whole = mask(text, detector)  # the whole-text result is the oracle

    for cut in range(len(text) + 1):
        masker = PiiStreamMasker(detector)
        streamed = masker.feed(text[:cut]) + masker.feed(text[cut:]) + masker.finish()

        assert streamed == whole, (cut, streamed)


def test_one_character_at_a_time_gives_the_same_answer_for_a_wrapped_number(
    detector: PresidioDetector,
) -> None:
    text = "Phone: 98765\n43210. Done here."
    masker = PiiStreamMasker(detector)

    streamed = "".join(masker.feed(character) for character in text) + masker.finish()

    assert streamed == mask(text, detector)
    assert placeholder("PHONE") in streamed


def test_a_line_break_after_a_word_still_releases_the_line(detector: PresidioDetector) -> None:
    masker = PiiStreamMasker(detector)

    assert masker.feed("line one\nline two").startswith("line one")


def test_a_line_break_after_a_digit_holds_the_line_until_more_text_arrives(
    detector: PresidioDetector,
) -> None:
    masker = PiiStreamMasker(detector)

    assert masker.feed("Total 42\n") == ""  # a number may go on after the break
    assert masker.finish() == "Total 42\n"


def test_a_long_text_without_a_sentence_end_after_a_digit_line_break_is_still_flushed(
    detector: PresidioDetector,
) -> None:
    masker = PiiStreamMasker(detector)
    text = "word " * 200 + "7\n" + "more " * 40  # no full stop: the force flush has to work

    released = masker.feed(text)

    assert 0 < len(released) <= len(text) - 40
