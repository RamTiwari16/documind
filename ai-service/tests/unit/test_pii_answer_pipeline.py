"""M5 P8: the answer pipeline is `OutputFilter` first, then `PiiStreamMasker`.

Masking after the filter must leave the `[n]` citation markers and the citation list as the filter
decided them, must catch values the filter let through (a link label, the text between two tags),
and must give the same answer however the model's text is cut. The real detector is used.
"""

import re

import pytest

from app.adapters.pii.presidio_detector import PresidioDetector
from app.core.output_filter import OutputFilter, Verdict
from app.core.pii import PiiStreamMasker
from tests.pii_helpers import (
    every_chunking,
    no_network,  # noqa: F401  (autouse: nothing in this module may use the network)
    placeholder,
)

CANARY = "qx-0123456789abcdef"
VALID = frozenset({1, 2, 3})
MARKER = re.compile(r"\[\d+\]")


@pytest.fixture(scope="module")
def detector() -> PresidioDetector:
    return PresidioDetector()


def pipeline(
    pieces: list[str], detector: PresidioDetector, *, valid: frozenset[int] = VALID
) -> tuple[str, OutputFilter, PiiStreamMasker]:
    """What the orchestrator does with the model's text: filter, then mask."""
    output_filter = OutputFilter(canary=CANARY, valid_citations=valid)
    masker = PiiStreamMasker(detector)
    shown = [masker.feed(output_filter.feed(piece)) for piece in pieces]
    shown.append(masker.feed(output_filter.finish()))
    shown.append(masker.finish())
    return "".join(shown), output_filter, masker


def answer(text: str, detector: PresidioDetector) -> str:
    return pipeline([text], detector)[0]


ANSWER = (
    "Your PAN is ABCPE1234F [1]. Contact ram.t@example.co.in [2]. "
    "Call +91 98765 43210 [1]. Aadhaar 2345 6789 0124 [3]."
)
MASKED_ANSWER = (
    f"Your PAN is {placeholder('PAN')} [1]. Contact {placeholder('EMAIL')} [2]. "
    f"Call {placeholder('PHONE')} [1]. Aadhaar {placeholder('AADHAAR')} [3]."
)


def test_values_are_masked_and_the_markers_stay_where_they_were(
    detector: PresidioDetector,
) -> None:
    shown, output_filter, masker = pipeline([ANSWER], detector)

    assert shown == MASKED_ANSWER
    assert output_filter.verdict is Verdict.OK
    assert output_filter.cited == [1, 2, 3]
    assert masker.masked is True


def test_the_answer_is_the_same_however_the_model_text_is_cut(detector: PresidioDetector) -> None:
    whole, whole_filter, _ = pipeline([ANSWER], detector)

    for index, pieces in enumerate(every_chunking(ANSWER, seed=42, random_runs=20)):
        shown, output_filter, masker = pipeline(pieces, detector)
        assert shown == whole == MASKED_ANSWER, index
        assert output_filter.cited == whole_filter.cited
        assert output_filter.verdict == whole_filter.verdict
        assert masker.masked is True


@pytest.mark.parametrize(
    "text",
    [
        ANSWER,
        "Two sources [1][2] agree, as do [1, 2] and [3]. Mail ram.t@example.co.in [1, 3].",
        "Phone 98765 43210 [1]\nPAN ABCPE1234F [2]\n\n- Aadhaar 2345 6789 0124 [3]",
        "No values here, only [1] markers and 12 pages [2] and Rs. 12,34,567.00 [3].",
        "Hindi: फ़ोन +91 98765 43210 [१] और [२, ३] समाप्त\u0964",
    ],
)
def test_masking_neither_adds_nor_removes_a_citation_marker(
    detector: PresidioDetector, text: str
) -> None:
    shown, output_filter, _ = pipeline([text], detector)

    assert MARKER.findall(shown) == MARKER.findall(output_filter.output)
    # The citation list and the markers a reader sees agree, in order of first citation.
    first_seen: list[int] = []
    for marker in MARKER.findall(shown):
        number = int(marker[1:-1])
        if number not in first_seen:
            first_seen.append(number)
    assert first_seen == output_filter.cited


def test_a_marker_right_after_a_value_is_still_a_marker(detector: PresidioDetector) -> None:
    shown = answer("Aadhaar 2345 6789 0124 [1].", detector)

    assert shown == f"Aadhaar {placeholder('AADHAAR')} [1]."


def test_a_phone_number_followed_by_a_marker_is_masked(detector: PresidioDetector) -> None:
    shown = answer("You can call +91 98765 43210 [1].", detector)

    assert shown == f"You can call {placeholder('PHONE')} [1]."


def test_an_answer_without_values_comes_out_exactly_as_the_filter_made_it(
    detector: PresidioDetector,
) -> None:
    text = "The total is 1234567890 rupees [1] on page 12 [2] (Rs. 12,34,567.00)."

    shown, output_filter, masker = pipeline([text], detector)

    assert shown == output_filter.output == text
    assert masker.masked is False


def test_an_unknown_marker_is_removed_by_the_filter_and_the_value_next_to_it_is_masked(
    detector: PresidioDetector,
) -> None:
    shown, output_filter, _ = pipeline(["PAN ABCPE1234F [9] and again [1]."], detector)

    assert "ABCPE1234F" not in shown
    assert "[9]" not in shown
    assert MARKER.findall(shown) == ["[1]"]
    assert output_filter.cited == [1]


def test_the_label_of_a_removed_link_is_masked_when_it_holds_a_value(
    detector: PresidioDetector,
) -> None:
    text = "See [write to ram.t@example.co.in](https://evil.test/x?e=ram.t@example.co.in) [1]."

    shown, output_filter, _ = pipeline([text], detector)

    assert "ram.t@example.co.in" not in shown
    assert "evil.test" not in shown
    assert placeholder("EMAIL") in shown
    assert output_filter.verdict is Verdict.OK


def test_a_value_between_removed_tags_is_masked(detector: PresidioDetector) -> None:
    shown, _, _ = pipeline(["Use <b>ABCPE1234F</b> as the reference [1]."], detector)

    assert "ABCPE1234F" not in shown
    assert placeholder("PAN") in shown
    assert "<" not in shown


def test_the_verdict_of_the_filter_does_not_depend_on_the_masking(
    detector: PresidioDetector,
) -> None:
    shown, output_filter, _ = pipeline(["Your PAN is ABCPE1234F, no source."], detector)

    assert output_filter.verdict is Verdict.NO_CITATION  # the caller turns this into an error
    assert "ABCPE1234F" not in shown


def test_hindi_markers_in_any_script_become_ascii_markers_and_values_are_masked(
    detector: PresidioDetector,
) -> None:
    shown, output_filter, _ = pipeline(
        ["फ़ोन +91 98765 43210 [१] है\u0964 ईमेल ram.t@example.co.in [२]\u0964"], detector
    )

    assert shown == (f"फ़ोन {placeholder('PHONE')} [1] है\u0964 ईमेल {placeholder('EMAIL')} [2]\u0964")
    assert output_filter.cited == [1, 2]
