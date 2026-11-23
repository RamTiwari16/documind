"""M5 P8: the real `PresidioDetector` (Presidio analyzer 2.2.366, blank spaCy pipeline, offline).

The detector finds four kinds of value (Aadhaar, PAN, e-mail, phone) and nothing else. What it must
leave alone matters as much: amounts, page numbers, `[n]` citation markers, dates and ids appear in
every answer, and a mask over them would make answers unreadable.

Presidio runs locally, so these tests use the real thing. The module runs under a network guard.
"""

import dataclasses
import inspect
import time
from typing import get_args

import pytest

from app.adapters.pii.base import PiiEntity, PiiSpan
from app.adapters.pii.presidio_detector import PresidioDetector
from tests.pii_helpers import (
    NetworkGuard,
    aadhaar_number,
    hyphenated,
    is_verhoeff_valid,
    no_network,  # noqa: F401  (autouse: nothing in this module may use the network)
    random_aadhaar_numbers,
    spaced,
    verhoeff_check_digit,
)


@pytest.fixture(scope="module")
def detector() -> PresidioDetector:
    return PresidioDetector()


def found(detector: PresidioDetector, text: str) -> list[tuple[str, str]]:
    return sorted((span.entity, text[span.start : span.end]) for span in detector.find(text))


def entities(detector: PresidioDetector, text: str) -> set[str]:
    return {entity for entity, _ in found(detector, text)}


# ---- the pinned types ----------------------------------------------------------------------------


def test_the_four_entities_are_aadhaar_pan_email_and_phone() -> None:
    assert set(get_args(PiiEntity)) == {"AADHAAR", "PAN", "EMAIL", "PHONE"}


def test_a_span_is_a_frozen_slotted_triple_of_entity_start_end() -> None:
    span = PiiSpan("PAN", 3, 13)

    assert (span.entity, span.start, span.end) == ("PAN", 3, 13)
    assert [item.name for item in dataclasses.fields(PiiSpan)] == ["entity", "start", "end"]
    assert span == PiiSpan("PAN", 3, 13)
    assert hash(span) == hash(PiiSpan("PAN", 3, 13))
    with pytest.raises(dataclasses.FrozenInstanceError):
        span.start = 4  # type: ignore[misc]
    assert not hasattr(span, "__dict__")


def test_the_default_score_threshold_is_point_four() -> None:
    assert inspect.signature(PresidioDetector).parameters["score_threshold"].default == 0.4


# ---- the test helper itself (so the numbers below can be trusted) --------------------------------


def test_the_verhoeff_helper_matches_published_examples() -> None:
    # Wikipedia's worked examples: 236 -> 3, 12345 -> 1, 142857 -> 0.
    assert verhoeff_check_digit("236") == "3"
    assert verhoeff_check_digit("12345") == "1"
    assert verhoeff_check_digit("142857") == "0"
    assert is_verhoeff_valid("2363")
    assert not is_verhoeff_valid("2364")
    # The example used in the plan and the spec checks out as well.
    assert is_verhoeff_valid("234567890124")


# ---- Aadhaar -------------------------------------------------------------------------------------

VALID_AADHAAR = ["234567890124", *random_aadhaar_numbers(10)]


@pytest.mark.parametrize("number", VALID_AADHAAR)
def test_an_aadhaar_number_with_a_valid_checksum_is_found_in_every_notation(
    detector: PresidioDetector, number: str
) -> None:
    for written in (number, spaced(number), hyphenated(number)):
        text = f"Aadhaar: {written}."
        assert ("AADHAAR", written) in found(detector, text), text


def test_the_example_of_the_plan_is_found_with_its_exact_span(detector: PresidioDetector) -> None:
    assert found(detector, "My number is 2345 6789 0124.") == [("AADHAAR", "2345 6789 0124")]


@pytest.mark.parametrize("payload", ["23456789012", "98765432109", "55555555555", "40123456789"])
def test_a_twelve_digit_number_with_a_bad_checksum_is_not_an_aadhaar_number(
    detector: PresidioDetector, payload: str
) -> None:
    right = verhoeff_check_digit(payload)
    for wrong in "0123456789":
        if wrong == right:
            continue
        for written in (payload + wrong, spaced(payload + wrong)):
            assert "AADHAAR" not in entities(detector, f"Number {written}."), written


@pytest.mark.parametrize("first", ["0", "1"])
def test_an_aadhaar_number_never_starts_with_zero_or_one(
    detector: PresidioDetector, first: str
) -> None:
    number = aadhaar_number(first + "2345678901")

    assert is_verhoeff_valid(number)
    assert "AADHAAR" not in entities(detector, f"Number {number} and {spaced(number)}.")


def test_two_numbers_in_one_line_are_two_spans(detector: PresidioDetector) -> None:
    first, second = random_aadhaar_numbers(2, seed=7)

    result = found(detector, f"{spaced(first)}, {spaced(second)}")

    assert [value for entity, value in result if entity == "AADHAAR"] == sorted(
        [spaced(first), spaced(second)]
    )


# ---- PAN -----------------------------------------------------------------------------------------


def test_a_pan_with_a_label_is_found_with_its_exact_span(detector: PresidioDetector) -> None:
    assert found(detector, "PAN: ABCPE1234F") == [("PAN", "ABCPE1234F")]
    assert found(detector, "Her PAN is ABCPE1234F, please verify.") == [("PAN", "ABCPE1234F")]


@pytest.mark.parametrize("holder", list("ABCFGHJLPT"))
def test_a_pan_whose_fourth_letter_is_a_valid_holder_type_is_found(
    detector: PresidioDetector, holder: str
) -> None:
    pan = f"ABC{holder}E1234F"

    assert found(detector, f"PAN {pan}") == [("PAN", pan)]


@pytest.mark.parametrize("holder", list("DEIKMNOQRSUVWXYZ"))
def test_a_pan_whose_fourth_letter_is_not_a_holder_type_is_not_found(
    detector: PresidioDetector, holder: str
) -> None:
    assert found(detector, f"PAN ABC{holder}E1234F") == []


@pytest.mark.parametrize("text", ["ABCPE1234F9", "xABCPE1234F", "ABCPE1234FX", "ABCPE12345"])
def test_a_pan_shape_inside_a_longer_token_is_not_a_pan(
    detector: PresidioDetector, text: str
) -> None:
    assert "PAN" not in entities(detector, f"Code {text} end")


# ---- phone ---------------------------------------------------------------------------------------


@pytest.mark.parametrize(
    "number",
    [
        "+91 98765 43210",
        "+91-9876543210",
        "+919876543210",
        "09876543210",
        "98765 43210",
        "9876543210",
        "+44 20 7946 0958",
        "+1 415 555 2671",
    ],
)
def test_indian_formats_and_plus_prefixed_international_numbers_are_found_whole(
    detector: PresidioDetector, number: str
) -> None:
    assert found(detector, f"Call me on {number} tomorrow.") == [("PHONE", number)]


@pytest.mark.parametrize(
    ("text", "number"),
    [
        ("Phone: +91 98765 43210 [1].", "+91 98765 43210"),
        ("The phone is 98765 43210 [12].", "98765 43210"),
        ("Call 98765 43210 [1, 2].", "98765 43210"),
        ("[1] 98765 43210 is the helpline.", "98765 43210"),
        ("Call 9876543210 [1].", "9876543210"),
    ],
)
def test_a_phone_number_next_to_a_citation_marker_is_still_found(
    detector: PresidioDetector, text: str, number: str
) -> None:
    # Presidio's own phone recogniser reads "98765 43210 [1" as one malformed number and finds
    # nothing, and an answer always has a marker at the end of the sentence that has the number.
    assert found(detector, text) == [("PHONE", number)]


def test_two_phone_numbers_are_two_spans(detector: PresidioDetector) -> None:
    assert found(detector, "Tel 9876543210 / Fax 98765 43211") == [
        ("PHONE", "98765 43211"),
        ("PHONE", "9876543210"),
    ]


# ---- e-mail --------------------------------------------------------------------------------------


@pytest.mark.parametrize(
    "address",
    ["ram.t@example.co.in", "a.b-c_d+tag@sub.example.org", "RAM@EXAMPLE.COM", "x@example.com"],
)
def test_an_email_address_is_found_whole(detector: PresidioDetector, address: str) -> None:
    assert found(detector, f"Write to {address}.") == [("EMAIL", address)]
    assert found(detector, f"Write to {address} [1].") == [("EMAIL", address)]


@pytest.mark.parametrize(
    "text",
    ["ram.t@example", "ram.t@localhost", "@ram", "ram@", "x@y.invalidtld", "a @ b dot com"],
)
def test_something_that_is_not_an_address_is_not_an_email(
    detector: PresidioDetector, text: str
) -> None:
    assert "EMAIL" not in entities(detector, f"See {text} now.")


def test_email_validation_is_offline_and_no_socket_is_opened(no_network: NetworkGuard) -> None:  # noqa: F811
    attempts_before = list(no_network.attempts)

    fresh = PresidioDetector()
    result = found(fresh, "Contact ram.t@example.co.in or ravi@example.com for details.")

    assert result == [("EMAIL", "ram.t@example.co.in"), ("EMAIL", "ravi@example.com")]
    # tldextract catches a refused connection and falls back to its snapshot, so the refusal alone
    # proves nothing: its attempts are recorded.
    assert no_network.attempts == attempts_before == []


# ---- what must never be masked -------------------------------------------------------------------

LEAVE_ALONE = [
    "1234567890",
    "Total 1234567890 rupees",
    "Rs. 1234567890.",
    "The budget is 5000000000 this year.",
    "12,34,567.00",
    "Rs 12,34,56,789 and 5,00,00,000",
    "Invoice 2026112012345",
    "Page 12",
    "See page 1234, p. 56 and section 3.4.5.",
    "Page 5 of 10",
    "[1]",
    "[12]",
    "see [1, 2]",
    "See [3] and [4].",
    "123e4567-e89b-12d3-a456-426614174000",  # its last 12 digits happen to pass the Verhoeff check
    "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
    "id 550e8400-e29b-41d4-a716-446655440000",
    "2026-11-20",
    "20/11/2026",
    "20.11.2026",
    "2026-11-20T10:00:00Z",
    "12:30:45",
    "v1.2.3 and 3.14159265",
]


@pytest.mark.parametrize("text", LEAVE_ALONE)
def test_amounts_page_numbers_markers_dates_and_ids_are_not_pii(
    detector: PresidioDetector, text: str
) -> None:
    assert found(detector, text) == []


def test_only_the_value_is_found_in_a_sentence_full_of_look_alikes(
    detector: PresidioDetector,
) -> None:
    text = (
        "Total 1234567890 rupees on page 12 [1], ref 123e4567-e89b-12d3-a456-426614174000, "
        "dated 20/11/2026: call 98765 43210."
    )

    assert found(detector, text) == [("PHONE", "98765 43210")]


# ---- Hindi and offsets ---------------------------------------------------------------------------


@pytest.mark.parametrize(
    ("text", "entity", "value"),
    [
        ("मेरा आधार नंबर 2345 6789 0124 है\u0964", "AADHAAR", "2345 6789 0124"),
        ("मेरा फ़ोन +91 98765 43210 है\u0964", "PHONE", "+91 98765 43210"),
        ("मेरा नंबर 98765 43210\u0964", "PHONE", "98765 43210"),
        ("मेरा पैन ABCPE1234F है", "PAN", "ABCPE1234F"),
        ("ईमेल ram.t@example.co.in पर भेजें\u0964", "EMAIL", "ram.t@example.co.in"),
    ],
)
def test_values_inside_hindi_sentences_are_found(
    detector: PresidioDetector, text: str, entity: str, value: str
) -> None:
    assert found(detector, text) == [(entity, value)]


def test_offsets_are_character_offsets_into_the_original_text(detector: PresidioDetector) -> None:
    text = "😀 नमस्ते 😀 PAN ABCPE1234F और ram.t@example.co.in 😀 सब ठीक"

    spans = detector.find(text)

    assert sorted((span.entity, text[span.start : span.end]) for span in spans) == [
        ("EMAIL", "ram.t@example.co.in"),
        ("PAN", "ABCPE1234F"),
    ]
    assert all(0 <= span.start < span.end <= len(text) for span in spans)


# ---- the contract of find ------------------------------------------------------------------------


def test_find_returns_a_list_of_spans_with_the_four_entity_names(
    detector: PresidioDetector,
) -> None:
    text = "PAN ABCPE1234F, Aadhaar 2345 6789 0124, ram.t@example.co.in, +91 98765 43210."

    spans = detector.find(text)

    assert isinstance(spans, list)
    assert all(isinstance(span, PiiSpan) for span in spans)
    assert {span.entity for span in spans} == {"PAN", "AADHAAR", "EMAIL", "PHONE"}


@pytest.mark.parametrize("text", ["", " ", "\n\n", "Nothing personal here, just words."])
def test_find_returns_an_empty_list_when_there_is_nothing(
    detector: PresidioDetector, text: str
) -> None:
    assert detector.find(text) == []


def test_the_same_text_gives_the_same_spans_every_time(detector: PresidioDetector) -> None:
    text = "Mail ram.t@example.co.in, call 98765 43210, PAN ABCPE1234F."

    assert detector.find(text) == detector.find(text)


def test_a_higher_score_threshold_leaves_out_what_the_default_finds() -> None:
    strict = PresidioDetector(score_threshold=0.99)
    normal = PresidioDetector()

    assert found(normal, "PAN: ABCPE1234F") == [("PAN", "ABCPE1234F")]
    assert found(strict, "PAN: ABCPE1234F") == []


@pytest.mark.parametrize(
    "text",
    [
        "\x00\x01\x02",
        "😀" * 400,
        "a" * 1000,
        "a.b" * 300 + "@",
        "a@" * 400,
        "1 " * 400,
        "9" * 1000,
        "+" * 1000,
        "A" * 1000 + "1234F",
    ],
)
def test_odd_and_hostile_text_is_handled_quickly_and_does_not_raise(
    detector: PresidioDetector, text: str
) -> None:
    started = time.monotonic()

    result = detector.find(text)

    assert isinstance(result, list)
    assert time.monotonic() - started < 5.0


def test_a_long_text_with_one_value_at_the_end(detector: PresidioDetector) -> None:
    text = "ordinary words, nothing else. " * 300 + "PAN ABCPE1234F"

    assert found(detector, text) == [("PAN", "ABCPE1234F")]
