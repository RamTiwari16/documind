"""M5 P8: `app/core/pii.py`, masking a text and masking a stream.

`mask_text(text, spans)` replaces spans by placeholders, `mask` and `has_pii` use a detector, and
`PiiStreamMasker` masks an answer while it streams. The stream masker holds text back until a
sentence ends (`.`, `!`, `?` or `\u0964` followed by whitespace) or a line ends, force-flushes at
whitespace once more than 600 characters are pending (never inside a 40-character tail, and never
inside a value), and gives the same output however its input is cut. The mechanics are tested with
a regex detector; a few end-to-end checks use the real `PresidioDetector`.
"""

import itertools
import random

import pytest

from app.adapters.pii.base import PiiSpan
from app.adapters.pii.presidio_detector import PresidioDetector
from app.core.pii import PiiStreamMasker, has_pii, mask, mask_text
from tests.pii_helpers import (
    AADHAAR_VALUE,
    ALL_VALUES,
    EMAIL_VALUE,
    PAN_VALUE,
    PHONE_VALUE,
    BrokenDetector,
    RegexDetector,
    every_chunking,
    no_network,  # noqa: F401  (autouse: nothing in this module may use the network)
    placeholder,
    random_chunks,
)

ENTITIES = ("AADHAAR", "PAN", "EMAIL", "PHONE")


@pytest.fixture(scope="module")
def real() -> PresidioDetector:
    return PresidioDetector()


def stream(pieces: list[str], detector: object = None) -> tuple[list[str], PiiStreamMasker]:
    """Feeds the pieces, then finishes: the output of every call, and the masker."""
    masker = PiiStreamMasker(detector or RegexDetector())  # type: ignore[arg-type]
    outputs = [masker.feed(piece) for piece in pieces]
    outputs.append(masker.finish())
    return outputs, masker


def streamed(pieces: list[str], detector: object = None) -> str:
    return "".join(stream(pieces, detector)[0])


# ---- mask_text -----------------------------------------------------------------------------------


def test_the_placeholders_are_the_entity_name_between_single_angle_quotation_marks() -> None:
    for entity in ENTITIES:
        assert mask_text("SECRET", [PiiSpan(entity, 0, 6)]) == f"\u2039{entity}\u203a"  # type: ignore[arg-type]


@pytest.mark.parametrize("entity", ENTITIES)
def test_a_placeholder_holds_no_bracket_angle_bracket_quote_or_digit(entity: str) -> None:
    masked = mask_text("SECRET", [PiiSpan(entity, 0, 6)])  # type: ignore[arg-type]

    assert not set(masked) & set("<>[]()&\"'`0123456789")


def test_text_without_spans_is_returned_unchanged() -> None:
    assert mask_text("Nothing personal here.", []) == "Nothing personal here."
    assert mask_text("", []) == ""


@pytest.mark.parametrize("entity", ENTITIES)
def test_a_span_is_replaced_by_the_placeholder_of_its_entity(entity: str) -> None:
    assert mask_text("before SECRET after", [PiiSpan(entity, 7, 13)]) == (  # type: ignore[arg-type]
        f"before {placeholder(entity)} after"
    )


def test_spans_at_the_start_and_the_end_of_the_text_are_replaced() -> None:
    text = "SECRET in the middle SECRET"

    result = mask_text(text, [PiiSpan("PAN", 0, 6), PiiSpan("PHONE", 21, 27)])

    assert result == f"{placeholder('PAN')} in the middle {placeholder('PHONE')}"


def test_several_spans_are_replaced_whatever_the_order_they_come_in() -> None:
    text = "a 111 b 222 c 333 d"
    spans = [PiiSpan("PAN", 2, 5), PiiSpan("EMAIL", 8, 11), PiiSpan("PHONE", 14, 17)]
    expected = f"a {placeholder('PAN')} b {placeholder('EMAIL')} c {placeholder('PHONE')} d"

    assert mask_text(text, spans) == expected
    assert mask_text(text, list(reversed(spans))) == expected
    assert mask_text(text, [spans[1], spans[2], spans[0]]) == expected


def test_overlapping_spans_are_merged_and_the_longest_names_the_placeholder() -> None:
    text = "0123456789ABCDEF"

    first_longer = mask_text(text, [PiiSpan("AADHAAR", 0, 10), PiiSpan("PHONE", 5, 12)])
    second_longer = mask_text(text, [PiiSpan("AADHAAR", 0, 6), PiiSpan("PHONE", 2, 12)])

    assert first_longer == f"{placeholder('AADHAAR')}CDEF"  # the union [0, 12) is replaced
    assert second_longer == f"{placeholder('PHONE')}CDEF"


def test_a_span_inside_another_disappears_into_it() -> None:
    text = "xx0123456789yy"

    result = mask_text(text, [PiiSpan("EMAIL", 5, 8), PiiSpan("PAN", 2, 12)])

    assert result == f"xx{placeholder('PAN')}yy"


def test_the_same_span_twice_is_one_placeholder() -> None:
    span = PiiSpan("PAN", 2, 8)

    assert mask_text("x SECRET y", [span, span]) == f"x {placeholder('PAN')} y"


def test_a_chain_of_overlapping_spans_leaves_nothing_of_any_of_them() -> None:
    text = "ab" + "01234567890123" + "cd"

    result = mask_text(
        text, [PiiSpan("PAN", 2, 7), PiiSpan("EMAIL", 6, 11), PiiSpan("PHONE", 10, 16)]
    )

    assert result.startswith("ab")
    assert result.endswith("cd")
    assert not any(character.isdigit() for character in result)
    assert "\u2039" in result


def test_the_result_does_not_depend_on_the_order_of_the_spans_even_with_a_tie() -> None:
    text = "0123456789ABCDEFGHIJ"
    spans = [
        PiiSpan("PAN", 0, 6),
        PiiSpan("EMAIL", 3, 9),
        PiiSpan("PHONE", 12, 15),
    ]  # a tie: 6 and 6

    results = {mask_text(text, list(order)) for order in itertools.permutations(spans)}

    assert len(results) == 1


def test_text_around_the_spans_is_kept_exactly_newlines_and_hindi_included() -> None:
    text = "पहली पंक्ति\nफ़ोन 98765 43210 है\n\n- सूची [1]\r\nend"
    start = text.index(PHONE_VALUE)

    result = mask_text(text, [PiiSpan("PHONE", start, start + len(PHONE_VALUE))])

    assert result == text.replace(PHONE_VALUE, placeholder("PHONE"))


# ---- mask and has_pii ----------------------------------------------------------------------------


def test_mask_masks_what_the_detector_finds() -> None:
    detector = RegexDetector()

    assert mask(f"call {PHONE_VALUE} now", detector) == f"call {placeholder('PHONE')} now"
    assert mask("nothing here", detector) == "nothing here"


def test_mask_gives_the_detector_the_whole_text_once() -> None:
    detector = RegexDetector()
    text = f"mail {EMAIL_VALUE} or call {PHONE_VALUE}"

    mask(text, detector)

    assert detector.seen == [text]


def test_has_pii_says_whether_the_detector_found_anything() -> None:
    detector = RegexDetector()

    assert has_pii(f"my PAN is {PAN_VALUE}", detector) is True
    assert has_pii("my PAN is a secret", detector) is False
    assert has_pii("", detector) is False


def test_a_broken_detector_is_an_error_never_an_unmasked_text() -> None:
    with pytest.raises(RuntimeError):
        mask("call 98765 43210", BrokenDetector())
    with pytest.raises(RuntimeError):
        has_pii("is there anything?", BrokenDetector())


# ---- the stream masker: what it holds back -------------------------------------------------------


def test_a_new_masker_has_masked_nothing() -> None:
    assert PiiStreamMasker(RegexDetector()).masked is False


def test_nothing_is_released_before_a_sentence_ends() -> None:
    masker = PiiStreamMasker(RegexDetector())

    assert masker.feed("Hello there") == ""
    assert masker.feed(", this is still") == ""


@pytest.mark.parametrize("end", [".", "!", "?", "\u0964"])
def test_a_sentence_is_released_once_its_end_is_followed_by_whitespace(end: str) -> None:
    masker = PiiStreamMasker(RegexDetector())

    released = masker.feed(f"Hello world{end} Next")

    assert released.startswith(f"Hello world{end}")
    assert "Next" not in released


def test_a_full_stop_at_the_very_end_is_not_yet_a_sentence_end() -> None:
    masker = PiiStreamMasker(RegexDetector())

    first = masker.feed("Done.")
    second = masker.feed(" And more")

    assert first == ""
    assert (first + second).startswith("Done.")
    assert "And" not in first + second


def test_a_full_stop_inside_a_number_or_an_address_is_not_a_sentence_end() -> None:
    masker = PiiStreamMasker(RegexDetector())

    assert masker.feed(f"Total 12.50 rupees, write to {EMAIL_VALUE} today") == ""


@pytest.mark.parametrize("newline", ["\n", "\r\n"])
def test_a_line_end_releases_the_line(newline: str) -> None:
    masker = PiiStreamMasker(RegexDetector())

    released = masker.feed(f"line one{newline}line two")

    assert "line one" in released
    assert "line two" not in released


def test_only_whole_sentences_are_released() -> None:
    masker = PiiStreamMasker(RegexDetector())

    released = masker.feed("First one. Second one. Third is not fini")

    assert "First one." in released
    assert "Second one." in released
    assert "Third" not in released


def test_the_held_back_text_comes_out_at_the_end_of_the_stream() -> None:
    masker = PiiStreamMasker(RegexDetector())

    assert masker.feed("An unfinished sentence") == ""
    assert masker.finish() == "An unfinished sentence"


def test_finish_twice_and_feeding_after_the_end_give_nothing() -> None:
    masker = PiiStreamMasker(RegexDetector())
    masker.feed("The end.")

    assert masker.finish() == "The end."
    assert masker.finish() == ""
    assert masker.feed("late text. ") == ""


def test_empty_pieces_are_fine() -> None:
    masker = PiiStreamMasker(RegexDetector())

    assert masker.feed("") == ""
    assert masker.finish() == ""


def test_text_without_any_value_comes_out_exactly_as_it_went_in() -> None:
    text = "- item one [1]\n- item two\n\n| a | b |\r\n|---|---|\nA sentence. और एक\u0964  Done  "

    assert streamed([text]) == text
    assert streamed(list(text)) == text


# ---- the stream masker: the force flush ----------------------------------------------------------


def test_at_exactly_600_pending_characters_nothing_is_flushed_and_at_601_something_is() -> None:
    masker = PiiStreamMasker(RegexDetector())
    text = "abcd " * 120

    assert len(text) == 600
    assert masker.feed(text) == ""

    released = masker.feed("x")

    assert 0 < len(released) <= 601 - 40
    assert text.startswith(released)


def test_the_flush_is_at_whitespace_and_keeps_a_tail_of_forty_characters() -> None:
    text = "abcd " * 130
    masker = PiiStreamMasker(RegexDetector())

    released = masker.feed(text)
    tail = masker.finish()

    assert 0 < len(released) <= len(text) - 40
    assert text[len(released) - 1].isspace() or text[len(released)].isspace()
    assert len(tail) >= 40
    assert released + tail == text


def test_text_with_no_whitespace_cannot_be_flushed_early() -> None:
    masker = PiiStreamMasker(RegexDetector())

    assert masker.feed("a" * 1000) == ""
    assert masker.finish() == "a" * 1000


def test_a_long_text_without_a_sentence_end_streams_out_in_the_end_unchanged() -> None:
    text = "lorem ipsum dolor " * 200

    assert streamed([text]) == text
    assert streamed(random_chunks(text, random.Random(5))) == text


# ---- the stream masker: masking ------------------------------------------------------------------


def test_a_value_in_a_released_sentence_is_masked_and_flagged() -> None:
    masker = PiiStreamMasker(RegexDetector())

    released = masker.feed(f"Call {PHONE_VALUE} now. Then wait")

    assert released.startswith(f"Call {placeholder('PHONE')} now.")
    assert PHONE_VALUE not in released
    assert masker.masked is True


def test_a_value_in_the_held_back_tail_is_masked_at_the_end() -> None:
    masker = PiiStreamMasker(RegexDetector())

    assert masker.feed(f"Write to {EMAIL_VALUE}") == ""
    assert masker.finish() == f"Write to {placeholder('EMAIL')}"
    assert masker.masked is True


def test_a_value_that_ends_the_text_with_a_full_stop_keeps_the_stop() -> None:
    assert streamed([f"Mail {EMAIL_VALUE}."]) == f"Mail {placeholder('EMAIL')}."


def test_a_value_split_across_pieces_is_masked_whole() -> None:
    pieces = ["Call 98765 ", "43210 now. Bye."]

    assert streamed(pieces) == f"Call {placeholder('PHONE')} now. Bye."


def test_masked_stays_false_when_nothing_was_masked() -> None:
    _, masker = stream(["Nothing personal. Really nothing"])

    assert masker.masked is False


@pytest.mark.parametrize("value", ALL_VALUES)
def test_no_prefix_of_the_output_ever_holds_a_raw_value(value: str) -> None:
    text = f"Please use {value} for the form. Thanks.\nAlso see {value}, again {value}"
    masker = PiiStreamMasker(RegexDetector())
    emitted = ""

    for character in text:
        emitted += masker.feed(character)
        assert value not in emitted
        assert not any(group in emitted for group in value.split() if len(group) > 3)
    emitted += masker.finish()

    assert value not in emitted
    assert emitted.count("\u2039") == 3


def test_every_kind_of_value_is_masked_in_a_running_text() -> None:
    text = (
        f"PAN {PAN_VALUE}, Aadhaar {AADHAAR_VALUE}.\nMail {EMAIL_VALUE} or call {PHONE_VALUE}! Bye"
    )

    assert streamed([text]) == (
        f"PAN {placeholder('PAN')}, Aadhaar {placeholder('AADHAAR')}.\n"
        f"Mail {placeholder('EMAIL')} or call {placeholder('PHONE')}! Bye"
    )


# ---- the stream masker: the same output however the input is cut ---------------------------------

CORPUS = [
    f"Your Aadhaar is {AADHAAR_VALUE}. PAN {PAN_VALUE}. Mail {EMAIL_VALUE}! Call {PHONE_VALUE}?",
    f"First line {PHONE_VALUE}\nsecond line {EMAIL_VALUE}\r\n\r\nthird {AADHAAR_VALUE}",
    f"मेरा फ़ोन {PHONE_VALUE} है\u0964 ईमेल {EMAIL_VALUE} पर भेजें\u0964 पैन {PAN_VALUE}",
    f"No end of sentence but values {AADHAAR_VALUE} and {EMAIL_VALUE} and {PHONE_VALUE}",
    f"Ends with a value: {AADHAAR_VALUE}",
    f"Ends with a value and a stop {EMAIL_VALUE}.",
    f"{PAN_VALUE}",
    f"Starts with a value {PHONE_VALUE}. Total 12.50 and [1] [2, 3] and 5.5.5.5 done.",
    "Nothing at all to mask, just words. Several sentences! Do they stay? Yes\u0964 Fine\n",
    "emoji \U0001f600 नमस्ते and 2 spaces  and a tab\tend. ",
    "",
    " ",
    ". . . ! ? \n . \n",
]


@pytest.mark.parametrize("text", CORPUS)
def test_the_same_text_gives_the_same_output_and_flag_however_it_is_cut(text: str) -> None:
    whole, whole_masker = stream([text])
    expected = "".join(whole)

    for index, pieces in enumerate(every_chunking(text, seed=99, random_runs=40)):
        outputs, masker = stream(pieces)
        assert "".join(outputs) == expected, (index, pieces[:5])
        assert masker.masked == whole_masker.masked


@pytest.mark.parametrize("text", CORPUS)
def test_the_stream_output_equals_masking_the_whole_text_at_once(text: str) -> None:
    detector = RegexDetector()

    assert streamed([text]) == mask(text, detector)
    assert streamed(list(text)) == mask(text, detector)


WORDS = ["lorem", "ipsum", "Total", "12.50", "[1]", "[2, 3]", "page", "12", "ok", "x@", "v1.2"]
ENDS = ["done.", "really?", "wow!", "समाप्त\u0964"]
BREAKS = ["\n", "\n\n", "\r\n"]


def random_text(rng: random.Random) -> str:
    tokens: list[str] = []
    for _ in range(rng.randint(1, 260)):
        kind = rng.random()
        if kind < 0.55:
            tokens.append(rng.choice(WORDS))
        elif kind < 0.78:
            tokens.append(rng.choice(ALL_VALUES))
        elif kind < 0.93:
            tokens.append(rng.choice(ENDS))
        else:
            tokens.append(rng.choice(BREAKS))
    return " ".join(tokens)


def test_random_texts_are_masked_exactly_like_the_whole_text_whatever_the_cuts() -> None:
    detector = RegexDetector()
    rng = random.Random(20261120)
    for case in range(120):
        text = random_text(rng)
        expected = mask(text, detector)
        chunkings = [[text], random_chunks(text, rng), random_chunks(text, rng)]
        if case % 8 == 0:
            chunkings.append(list(text))
        for pieces in chunkings:
            outputs, masker = stream(pieces)
            assert "".join(outputs) == expected, (case, text)
            assert masker.masked == bool(detector.find(text))


FILLER = "lorem "


@pytest.mark.parametrize("value", [AADHAAR_VALUE, EMAIL_VALUE, PHONE_VALUE, PAN_VALUE])
def test_a_force_flush_never_cuts_a_value_whatever_its_position_in_a_long_run(value: str) -> None:
    detector = RegexDetector()
    for words_before in [*range(80, 112), *range(172, 204)]:
        text = FILLER * words_before + value + " " + FILLER * 60
        expected = mask(text, detector)
        assert value not in expected
        chunkings = [[text], random_chunks(text, random.Random(words_before))]
        if words_before % 4 == 0:
            chunkings.append(list(text))
        for pieces in chunkings:
            assert streamed(pieces) == expected, (words_before, len(pieces))


# ---- a broken detector fails closed --------------------------------------------------------------


def test_a_broken_detector_raises_instead_of_releasing_unmasked_text() -> None:
    masker = PiiStreamMasker(BrokenDetector())

    with pytest.raises(RuntimeError):
        masker.feed("A whole sentence, call 98765 43210. And the next one")


def test_a_broken_detector_raises_at_the_end_of_the_stream_too() -> None:
    masker = PiiStreamMasker(BrokenDetector())

    assert masker.feed("an unfinished sentence with 98765 43210") == ""
    with pytest.raises(RuntimeError):
        masker.finish()


# ---- end to end with the real detector -----------------------------------------------------------

REAL_TEXT = (
    "Your Aadhaar is 2345 6789 0124. PAN: ABCPE1234F. "
    "Mail ram.t@example.co.in or call +91 98765 43210.\n"
    "Total 1234567890 rupees on page 12 [1], ref 123e4567-e89b-12d3-a456-426614174000 [2]."
)
REAL_EXPECTED = (
    f"Your Aadhaar is {placeholder('AADHAAR')}. PAN: {placeholder('PAN')}. "
    f"Mail {placeholder('EMAIL')} or call {placeholder('PHONE')}.\n"
    "Total 1234567890 rupees on page 12 [1], ref 123e4567-e89b-12d3-a456-426614174000 [2]."
)
REAL_HINDI = "मेरा फ़ोन +91 98765 43210 है\u0964 ईमेल ram.t@example.co.in पर भेजें\u0964 कुल 1234567890 रुपये"
REAL_HINDI_EXPECTED = (
    f"मेरा फ़ोन {placeholder('PHONE')} है\u0964 ईमेल {placeholder('EMAIL')} पर भेजें\u0964 "
    "कुल 1234567890 रुपये"
)


@pytest.mark.parametrize(
    ("text", "expected"), [(REAL_TEXT, REAL_EXPECTED), (REAL_HINDI, REAL_HINDI_EXPECTED)]
)
def test_the_real_detector_masks_a_streamed_answer_however_it_is_cut(
    real: PresidioDetector, text: str, expected: str
) -> None:
    for index, pieces in enumerate(every_chunking(text, seed=7, random_runs=15)):
        outputs, masker = stream(pieces, real)
        assert "".join(outputs) == expected, index
        assert masker.masked is True


def test_amounts_page_numbers_and_markers_pass_through_and_nothing_is_flagged(
    real: PresidioDetector,
) -> None:
    text = "Total 1234567890 rupees (Rs. 12,34,567.00) on page 12 [1]. See [2, 3] and p. 45.\n"

    for pieces in every_chunking(text, seed=3, random_runs=10):
        outputs, masker = stream(pieces, real)
        assert "".join(outputs) == text
        assert masker.masked is False


def test_masking_twice_changes_nothing_the_placeholders_are_not_pii(real: PresidioDetector) -> None:
    once = mask(REAL_TEXT, real)

    assert once == REAL_EXPECTED
    assert mask(once, real) == once
    assert has_pii(once, real) is False
    assert has_pii(REAL_TEXT, real) is True


def test_a_value_in_a_long_run_is_masked_by_the_real_detector_wherever_the_flush_falls(
    real: PresidioDetector,
) -> None:
    for words_before in range(88, 112, 3):
        text = FILLER * words_before + "call +91 98765 43210 today " + FILLER * 40
        expected = mask(text, real)
        assert "98765" not in expected
        for pieces in (
            [text],
            random_chunks(text, random.Random(words_before)),
            [text[i : i + 7] for i in range(0, len(text), 7)],
        ):
            assert streamed(pieces, real) == expected, words_before


def test_the_masked_digits_do_not_survive_in_any_piece_of_a_streamed_answer(
    real: PresidioDetector,
) -> None:
    masker = PiiStreamMasker(real)
    emitted = ""

    for character in REAL_TEXT:
        emitted += masker.feed(character)
        for raw in ("2345 6789 0124", "ABCPE1234F", "ram.t@example.co.in", "98765 43210"):
            assert raw not in emitted
        assert not any(part in emitted for part in ("2345 6789", "6789 0124", "98765", "43210"))
    emitted += masker.finish()

    assert emitted == REAL_EXPECTED
