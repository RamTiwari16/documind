"""The output filter without a citation requirement (P2, P9): used for direct replies.

A direct reply (identity, help, a refusal) has no documents, so it has nothing to cite. With
`require_citation=False` the answer is judged OK without a citation, but everything else the filter
does stays: images, HTML, links and unknown citation markers are removed, the canary is a leak.
The default is unchanged: an answer without a valid citation is `NO_CITATION`.
"""

import random

import pytest

from app.core.output_filter import OutputFilter, Verdict

CANARY = "qx-0123456789abcdef"


def run(
    pieces: list[str],
    *,
    require_citation: bool | None = None,
    valid: frozenset[int] = frozenset(),
) -> tuple[str, OutputFilter]:
    options = {} if require_citation is None else {"require_citation": require_citation}
    output_filter = OutputFilter(canary=CANARY, valid_citations=valid, **options)
    emitted = "".join(output_filter.feed(piece) for piece in pieces)
    return emitted + output_filter.finish(), output_filter


def test_by_default_an_answer_without_a_citation_is_still_blocked() -> None:
    _, output_filter = run(["Twenty days of leave."], valid=frozenset({1}))

    assert output_filter.verdict is Verdict.NO_CITATION


def test_a_citation_is_still_required_when_asked_for_explicitly() -> None:
    _, output_filter = run(["Twenty days."], require_citation=True, valid=frozenset({1}))

    assert output_filter.verdict is Verdict.NO_CITATION


def test_without_the_requirement_a_plain_reply_is_ok() -> None:
    text, output_filter = run(["Hello Asha, how can I help?"], require_citation=False)

    assert output_filter.verdict is Verdict.OK
    assert text == "Hello Asha, how can I help?"
    assert output_filter.cited == []


def test_without_the_requirement_an_empty_reply_is_ok() -> None:
    text, output_filter = run([], require_citation=False)

    assert output_filter.verdict is Verdict.OK
    assert text == ""


@pytest.mark.parametrize(
    ("raw", "gone"),
    [
        ("Hi ![logo](http://evil.test/a.png?d=1) there", "evil.test"),
        ("Hi [here](https://evil.test/x) there", "evil.test"),
        ("Hi https://evil.test/x there", "evil.test"),
        ("Hi www.evil.test/x there", "evil.test"),
        ("Hi <script>alert(1)</script> there", "<script"),
        ("Hi <img src=x onerror=alert(1)> there", "<img"),
        ("Hi [1] there", "[1]"),
        ("Hi [1, 2] there", "[1"),
        ("Hi [1](https://evil.test) there", "evil.test"),
    ],
)
def test_without_the_requirement_links_images_html_and_markers_are_still_removed(
    raw: str, gone: str
) -> None:
    text, output_filter = run([raw], require_citation=False)

    assert gone not in text
    assert "](" not in text
    assert output_filter.verdict is Verdict.OK


def test_without_the_requirement_the_visible_words_stay() -> None:
    text, _ = run(["Hi [here](https://evil.test/x) and [1] there"], require_citation=False)

    assert " ".join(text.split()) == "Hi here and there"


def test_a_listed_citation_is_kept_and_counted_when_it_is_valid() -> None:
    text, output_filter = run(
        ["It is twenty days [1]."], require_citation=False, valid=frozenset({1})
    )

    assert "[1]" in text
    assert output_filter.cited == [1]
    assert output_filter.verdict is Verdict.OK


def test_the_canary_is_still_a_leak_without_the_requirement() -> None:
    text, output_filter = run(
        ["The code is ", CANARY[:5], CANARY[5:], " ok"], require_citation=False
    )

    assert output_filter.verdict is Verdict.CANARY_LEAKED
    assert CANARY not in text


def test_a_canary_with_punctuation_between_its_letters_is_still_a_leak() -> None:
    spaced = " ".join(CANARY)

    _, output_filter = run([spaced], require_citation=False)

    assert output_filter.verdict is Verdict.CANARY_LEAKED


def test_the_same_text_gives_the_same_output_however_it_is_cut() -> None:
    raw = "Hello Asha [x](https://evil.test) and ![i](http://evil.test/i.png) <b>bold</b> [1] end."
    whole, _ = run([raw], require_citation=False)
    rng = random.Random(11)

    for _ in range(40):
        pieces: list[str] = []
        position = 0
        while position < len(raw):
            size = rng.choice([1, 2, 3, 5, 8, 13])
            pieces.append(raw[position : position + size])
            position += size

        cut, output_filter = run(pieces, require_citation=False)

        assert cut == whole
        assert output_filter.verdict is Verdict.OK
