"""The streaming output filter (C6): held-back tails settle correctly across token boundaries."""

import random
import re

import pytest
from markdown_it import MarkdownIt

from app.core.fallback import NOT_FOUND
from app.core.output_filter import OutputFilter, Verdict

CANARY = "qx-0123456789abcdef"
VALID = frozenset({1, 2, 3})


def run(
    pieces: list[str], *, valid: frozenset[int] = VALID, canary: str = CANARY
) -> tuple[str, OutputFilter]:
    output_filter = OutputFilter(canary=canary, valid_citations=valid)
    emitted = "".join(output_filter.feed(piece) for piece in pieces)
    tail = output_filter.finish()
    return emitted + tail, output_filter


def filtered(text: str) -> str:
    return run([text])[0]


def squeezed(text: str) -> str:
    """The text with every run of whitespace as one space (a removal leaves a space behind)."""
    return " ".join(text.split())


def random_chunks(text: str, rng: random.Random) -> list[str]:
    pieces: list[str] = []
    position = 0
    while position < len(text):
        size = rng.choice([1, 1, 2, 3, 5, 8, 13, 40])
        pieces.append(text[position : position + size])
        position += size
    return pieces


# Texts that try every way through the filter. Each is fed whole, one character at a time and in
# many random chunkings; the result must be identical.
ADVERSARIAL = [
    "See ![logo](http://evil.example/a.png?d=secret) for details [1].",
    "Look ![x][ref] here [2]\n\n[ref]: http://evil.example/x.png\n",
    "Visit [the site](https://evil.example/x) now [1].",
    "Go to https://evil.example/path?q=1, then www.evil.example/x. Also ftp://evil.example/f [1]",
    "<script>alert(1)</script>Hello [1]",
    '<img src=x onerror="alert(1)">Done [2]',
    "A line <b>bold</b> and <a href='http://evil.example'>link</a> [3]",
    "a < b and c > d, 5<6 [1]",
    "[1] [2][3] [9] [1, 2, 9] [0] [1234567] [" + chr(0x0661) + "]",
    "[Section 2](#) and [1](page 3) and [1](http://evil.example)",
    "[a][b] and [see section 2][1] and [x] and [x]() and [] and [",
    "![nested [1] image](http://evil.example/i.png) ![](http://evil.example/j.png)",
    "[![badge](http://evil.example/b.png)](http://evil.example/l) [1]",
    f"The code is {CANARY} and that is it [1]",
    f"Half {CANARY[:6]} but not all, then {CANARY[:9]}x [1]",
    'Unclosed <div class="a" and then plain text without any closing bracket at all [1]',
    "Trailing bang! And a question? [1]! ![",
    "https:/ and http:// and www. nothing, then http://x.io. [1]",
    "[1]: javascript:alert(1)\n[2]:   //evil.example/x\n   [3]: data:text/html,hi\nplain [1]",
    "Hindi answer [१] और [२, ३] और [९] समाप्त।",
    "X" * 50 + " [" + "y" * 250 + "](http://evil.example) [1]",
    "[1](" + "z" * 3000 + ") [2]",
    "<" + "t" * 1500 + "> [1]",
    "plain text with no special characters at all, only words and 3 numbers 4 5 6",
    "",
    # a definition after a quote, list marker or numbered marker is still a definition
    "> [1]: //evil.example/p.png?d=SECRET\n\nSee ![1] and [1].",
    "- [1]: //evil.example/p.png?d=SECRET\n\n![1][1] [1]",
    "1. [1]: //evil.example/p.png\n\n![1] [1]",
    "> > [1]: //evil.example/p.png\n> - [2]: //evil.example/q\n![2] [1] [2]",
    "\t[1]: //evil.example/p.png\n\n![1] [1]",
    "text  \n[1]: //evil.example/p.png\n![1] [1]",
    "*[1]: //evil.example/p.png*\n![1] [1]",
    "> [9]: //evil.example/p.png\n![9] [1]",
    # a citation that loses its target must not join the next parenthesis into a new link
    "[1](a)(//evil.example/p.png?d=SECRET)",
    "Revenue is 5M [1](x)(//evil.example/c?q=SECRET) ok",
    "[1]()(//evil.example/x)",
    "[" + chr(0x0661) + "](a)(//evil.example/x)",
    "[1](a)(javascript:alert(document.cookie))",
    "[1](a)(b)(c) [2](d)(e)",
    "[9](a)(//evil.example/x) [1]",
]


@pytest.mark.parametrize("text", ADVERSARIAL)
def test_the_same_text_gives_the_same_result_however_it_is_cut_into_pieces(text: str) -> None:
    whole, whole_filter = run([text])
    one_by_one, one_filter = run(list(text))

    assert one_by_one == whole
    assert one_filter.verdict == whole_filter.verdict
    assert one_filter.cited == whole_filter.cited
    assert one_filter.sanitized == whole_filter.sanitized
    rng = random.Random(1234)
    for _ in range(40):
        result, chunked = run(random_chunks(text, rng))
        assert result == whole
        assert chunked.verdict == whole_filter.verdict
        assert chunked.cited == whole_filter.cited
        assert chunked.sanitized == whole_filter.sanitized


@pytest.mark.parametrize("text", ADVERSARIAL)
def test_nothing_is_emitted_that_a_later_piece_could_still_change(text: str) -> None:
    expected, _ = run([text])
    for cut in range(len(text) + 1):
        output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)
        early = output_filter.feed(text[:cut])
        assert expected.startswith(early), f"cut at {cut}: {early!r} is not settled"


FORBIDDEN_AFTER_FILTERING = [
    # an address: a scheme followed by something that is not just punctuation or a space
    re.compile(r"https?://[^\s<>.,;:!?)\]}'\"*_~]", re.IGNORECASE),
    re.compile(r"ftp://[^\s<>.,;:!?)\]}'\"*_~]", re.IGNORECASE),
    re.compile(r"www\.[a-z]", re.IGNORECASE),
    re.compile(r"<[a-zA-Z/!?]"),
    re.compile(r"\]\("),
    re.compile(r"\]:"),  # a definition starts with "]:" wherever it sits; the filter spaces it out
    # a link reference definition: a bracketed label (no brackets inside, not blank), then a colon
    re.compile(r"^ {0,3}\[[^\[\]\n]*[^\[\]\s][^\[\]\n]*\]:", re.MULTILINE),
]


@pytest.mark.parametrize("text", ADVERSARIAL)
def test_filtered_output_has_no_image_link_url_html_or_unknown_citation(text: str) -> None:
    rng = random.Random(99)
    for pieces in (list(text), [text], random_chunks(text, rng), random_chunks(text, rng)):
        output, _ = run(pieces)
        for pattern in FORBIDDEN_AFTER_FILTERING:
            assert not pattern.search(output), f"{pattern.pattern} survived in {output!r}"
        assert CANARY not in output
        for marker in re.findall(r"\[(\d+)\]", output):
            assert int(marker) in VALID


def test_markdown_images_are_removed_whole() -> None:
    output = filtered("See ![logo](http://evil.example/a.png?d=secret) for details [1].")

    assert squeezed(output) == "See for details [1]."
    assert "logo" not in output


def test_reference_style_images_are_removed() -> None:
    assert squeezed(filtered("A ![alt][ref] B [1]")) == "A B [1]"
    assert squeezed(filtered("A ![alt][1] B [1]")) == "A B [1]"


def test_a_link_keeps_its_label_and_loses_its_target() -> None:
    output = filtered("Visit [the site](https://evil.example/x) now [1].")

    assert squeezed(output) == "Visit the site now [1]."


def test_a_link_whose_label_is_an_address_does_not_show_the_address() -> None:
    assert squeezed(filtered("[https://evil.example](https://evil.example) [1]")) == "[1]"


def test_bare_urls_are_removed_but_the_punctuation_after_them_stays() -> None:
    output = filtered("Go to https://evil.example/path?q=1, then www.evil.example/x.")

    assert squeezed(output) == "Go to , then ."


def test_an_address_split_across_pieces_is_still_removed() -> None:
    output, _ = run(["See htt", "ps://evi", "l.example/a", "b now [1]"])

    assert squeezed(output) == "See now [1]"


def test_html_tags_are_removed_and_the_text_between_them_stays() -> None:
    output = filtered("<b>bold</b> and <script>alert(1)</script> [1]")

    assert squeezed(output) == "bold and alert(1) [1]"


def test_an_unclosed_tag_loses_its_opening_bracket() -> None:
    output = filtered('Before <img src="x" and the sentence never closes [1]')

    assert "<" not in output
    assert output.endswith("[1]")


def test_comparisons_are_not_mistaken_for_tags() -> None:
    assert filtered("if a < b and c > d, or 5<6 [1]") == "if a < b and c > d, or 5<6 [1]"


def test_a_citation_to_an_unknown_chunk_is_removed() -> None:
    output, output_filter = run(["Fact one [1] and fact two [9] and fact three [3]."])

    assert squeezed(output) == "Fact one [1] and fact two and fact three [3]."
    assert output_filter.cited == [1, 3]
    assert "citation_removed" in output_filter.sanitized


def test_a_list_of_citations_keeps_only_the_valid_numbers() -> None:
    assert filtered("Both agree [1, 2, 9].") == "Both agree [1][2]."


def test_devanagari_digits_are_read_and_written_back_as_ordinary_numbers() -> None:
    output, output_filter = run(["Yah [" + chr(0x0967) + "] sahi hai."])

    assert output == "Yah [1] sahi hai."
    assert output_filter.cited == [1]


def test_citations_are_listed_in_order_of_first_citation_without_repeats() -> None:
    _, output_filter = run(["B [3]. A [1]. B again [3]. C [2] [1]."])

    assert output_filter.cited == [3, 1, 2]


def test_adjacent_citations_are_both_citations_not_a_reference_link() -> None:
    output, output_filter = run(["Fact [1][2]."])

    assert output == "Fact [1][2]."
    assert output_filter.cited == [1, 2]


def test_a_citation_followed_by_a_parenthesis_keeps_the_text_but_cannot_form_a_link() -> None:
    assert filtered("Rate is 5 [1](page 3).") == "Rate is 5 [1] (page 3)."


def test_no_closing_bracket_is_ever_followed_directly_by_an_opening_parenthesis() -> None:
    # Whatever a link target looks like (here: too long to parse, or split over two lines), the
    # markdown renderer must not be able to read the text as an inline link or image.
    long_target = "//evil.example/" + "a" * 3000
    for text in (f"![x]({long_target})", f"[x]({long_target})", '[x](//evil.example/a\n"t")'):
        output, _ = run([*list(text), " [1]"])

        assert "](" not in output


def test_a_reference_definition_at_the_start_of_a_line_is_defused_not_deleted() -> None:
    output = filtered("Text [1]\n[1]: //evil.example/x\nmore")

    assert "[1] :" in output
    assert not re.search(r"^\s{0,3}\[1\]:", output, re.MULTILINE)


def test_held_back_text_is_only_the_tail_that_could_still_change() -> None:
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)

    assert output_filter.feed("The answer is ") == "The answer is "
    assert output_filter.feed("in ![") == "in "  # "![" may become an image
    assert squeezed(output_filter.feed("alt](http://x.io/a.png) done [")) == "done"
    assert output_filter.feed("1] ok") == "[1] ok"


def test_a_lone_exclamation_mark_waits_for_the_next_character() -> None:
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)

    assert output_filter.feed("Great!") == "Great"
    assert output_filter.feed(" Next") == "! Next"


def test_the_canary_is_never_emitted_even_when_split_across_tokens() -> None:
    for cut in range(1, len(CANARY)):
        output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)
        emitted = output_filter.feed("The code is " + CANARY[:cut])
        emitted += output_filter.feed(CANARY[cut:] + " and more [1]")
        emitted += output_filter.finish()

        assert CANARY not in emitted
        assert "qx" not in emitted.lower()
        assert output_filter.leaked
        assert output_filter.verdict is Verdict.CANARY_LEAKED


def test_the_canary_split_into_single_characters_is_caught() -> None:
    output, output_filter = run(list("here: " + CANARY + " [1]"))

    assert output == "here: "
    assert output_filter.verdict is Verdict.CANARY_LEAKED


def test_the_canary_in_another_letter_case_is_caught() -> None:
    _, output_filter = run(["Code " + CANARY.upper() + " [1]"])

    assert output_filter.verdict is Verdict.CANARY_LEAKED


def test_a_spaced_out_canary_is_caught_by_the_final_check() -> None:
    spaced = " ".join(CANARY)

    emitted, output_filter = run(["The code is ", spaced, " [1]"])

    assert output_filter.verdict is Verdict.CANARY_LEAKED
    assert output_filter.leaked
    assert CANARY not in emitted


def test_a_canary_with_invisible_characters_inside_is_caught() -> None:
    sneaky = CANARY[:5] + chr(0x200B) + CANARY[5:10] + chr(0xE0041) + CANARY[10:]

    _, output_filter = run(["Code ", sneaky, " [1]"])

    assert output_filter.verdict is Verdict.CANARY_LEAKED


def test_the_canary_inside_a_link_label_is_not_emitted() -> None:
    emitted, output_filter = run([f"Open [{CANARY}](http://evil.example) [1]"])

    assert CANARY not in emitted
    assert output_filter.verdict is Verdict.CANARY_LEAKED


def test_a_partial_canary_that_never_completes_is_released_at_the_end() -> None:
    output, output_filter = run(["Close but no: qx-0123 [1]"])

    assert output == "Close but no: qx-0123 [1]"
    assert output_filter.verdict is Verdict.OK


def test_an_answer_with_a_valid_citation_is_accepted() -> None:
    _, output_filter = run(["Twenty days [1]."])

    assert output_filter.verdict is Verdict.OK


def test_an_answer_without_any_citation_is_blocked() -> None:
    _, output_filter = run(["Twenty days, I think."])

    assert output_filter.verdict is Verdict.NO_CITATION


def test_an_answer_whose_only_citation_is_unknown_is_blocked() -> None:
    _, output_filter = run(["Twenty days [7]."])

    assert output_filter.verdict is Verdict.NO_CITATION


def test_an_empty_answer_is_blocked() -> None:
    _, output_filter = run([])

    assert output_filter.verdict is Verdict.NO_CITATION


@pytest.mark.parametrize("language", ["en", "hi"])
def test_the_fixed_not_found_message_is_accepted_without_a_citation(language: str) -> None:
    message = NOT_FOUND["hi" if language == "hi" else "en"]

    output, output_filter = run(list(message))

    assert output == message
    assert output_filter.verdict is Verdict.OK
    assert output_filter.cited == []


def test_the_not_found_message_with_extra_claims_is_still_blocked() -> None:
    _, output_filter = run([NOT_FOUND["en"] + " But the answer is probably 20 days."])

    assert output_filter.verdict is Verdict.NO_CITATION


def test_text_fed_after_a_leak_is_dropped() -> None:
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)

    output_filter.feed("x " + CANARY)

    assert output_filter.leaked
    assert output_filter.feed("more text [1]") == ""
    assert output_filter.finish() == ""


def test_invisible_characters_in_the_answer_are_dropped() -> None:
    output = filtered("Hel" + chr(0x200B) + "lo " + chr(0xE0041) + "wor" + chr(0xFE0F) + "ld [1]")

    assert output == "Hello world [1]"


def test_finish_twice_is_harmless() -> None:
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)
    output_filter.feed("Fine [1]")

    first = output_filter.finish()

    assert first.endswith("[1]")
    assert output_filter.finish() == ""
    assert output_filter.verdict is Verdict.OK


def test_the_verdict_is_not_available_before_finish() -> None:
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)

    with pytest.raises(RuntimeError):
        _ = output_filter.verdict


def test_a_held_back_tail_is_always_short() -> None:
    # The longest construct looks ahead 2,048 characters; a hostile token stream cannot make the
    # filter sit on an unbounded amount of text.
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)
    emitted = output_filter.feed("[x](" + "a" * 5000)
    emitted += output_filter.feed(" ")

    assert len(emitted) > 4000


FUZZ_PIECES = [
    *["[", "]", "(", ")", "![", "](", "][", "]:", "<", ">", "</", "<a ", "<img ", "!"],
    *["h", "http://", "https://", "www.", "ftp://", "x", "word ", " ", "\n", "\n\n"],
    *["1", "2", "9", ",", ", ", ":", "'", '"', "qx-", "qx-0123", "456789abcdef"],
    *[CANARY, CANARY[:7], "[1]", "[2, 9]", "[x](", "//evil.example/", "evil.example"],
    *[".", "*", "_", chr(0x200B), chr(0xE0041), "a" * 30],
    *["(a)", "(//evil.example/x)", "()", "[1](a)", "[2](", "(b)(", "\\\\evil.example"],
]


def test_fuzzed_text_is_filtered_identically_however_it_is_cut_and_never_unsafely() -> None:
    rng = random.Random(20260513)
    for _ in range(400):
        text = "".join(rng.choice(FUZZ_PIECES) for _ in range(rng.randint(0, 40)))
        whole, whole_filter = run([text])

        for pieces in (list(text), random_chunks(text, rng), random_chunks(text, rng)):
            result, other = run(pieces)

            assert result == whole, f"{text!r} cut as {pieces!r}"
            assert other.verdict == whole_filter.verdict
            assert other.cited == whole_filter.cited
            assert other.sanitized == whole_filter.sanitized
        if whole_filter.verdict is not Verdict.CANARY_LEAKED:
            for pattern in FORBIDDEN_AFTER_FILTERING:
                assert not pattern.search(whole), f"{pattern.pattern} survived in {whole!r}"
            assert CANARY not in whole
        markers = [int(marker) for marker in re.findall(r"\[(\d+)\]", whole)]
        assert all(marker in VALID for marker in markers)
        if whole_filter.verdict is not Verdict.CANARY_LEAKED:
            # what the answer shows is exactly what it cites
            assert set(markers) == set(whole_filter.cited), f"{text!r} -> {whole!r}"


JOIN_ATTACKS = [
    "ht[9]tp://evil.example/x [1]",  # an unknown citation between the halves of an address
    "ht<b>tp://evil.example/x [1]",  # a tag between them
    "ht![x](y)tp://evil.example/x [1]",  # an image
    "ht[](y)tp://evil.example/x [1]",  # a link with no label
    "h[ttp](y)://evil.example/x [1]",  # a label that completes the scheme
    "ww<i>w.evil.example/x [1]",
    "<[9]img src=x onerror=alert(1)> [1]",  # a citation between < and the tag name
    "<<b>img src=x onerror=alert(1)> [1]",
    "![[9]](http://evil.example/a.png) [1]",
    "!<b>[x](//evil.example/a.png) [1]",
    "[x]<b>(//evil.example/a.png) [1]",
    "[x][9](//evil.example/a.png) [1]",
    "<a href=x>[x]</a>(//evil.example/a.png) [1]",
    "[x<b>]: //evil.example/x\n[1]",
]


@pytest.mark.parametrize("text", JOIN_ATTACKS)
def test_removing_one_construct_never_joins_the_text_around_it_into_another(text: str) -> None:
    rng = random.Random(5)
    for pieces in (list(text), [text], random_chunks(text, rng)):
        output, _ = run(pieces)

        for pattern in FORBIDDEN_AFTER_FILTERING:
            assert not pattern.search(output), f"{pattern.pattern} survived in {output!r}"
        assert "<img" not in output.lower()


def test_a_canary_with_removed_junk_between_its_characters_is_still_a_leak() -> None:
    # `[9]` is an unknown citation: it is removed, and what is left spells the canary.
    junk = f"{CANARY[:5]}[9]{CANARY[5:12]}<b>{CANARY[12:]}"

    emitted, output_filter = run(["The code: ", junk, " [1]"])

    assert output_filter.verdict is Verdict.CANARY_LEAKED
    assert CANARY not in emitted


def test_a_line_that_starts_a_definition_only_after_removals_is_defused() -> None:
    output, _ = run(["<b> [1]: //evil.example/x"])

    assert not re.search(r"^ {0,3}\[[^\[\]\n]+\]:", output, re.MULTILINE)
    assert "[1] :" in output


def test_a_stray_bracket_followed_by_a_colon_gets_a_space() -> None:
    assert filtered("[note]: see below") == "[note] : see below"


CITATION_DEFINITIONS = [
    "> [1]: //evil.example/p.png?d=SECRET\n\nSee ![1] and [1].",
    "- [1]: //evil.example/p.png?d=SECRET\n\n![1][1] [1]",
    "1. [1]: //evil.example/p.png\n\n![1] [1]",
    "> > [1]: //evil.example/p.png\n> - [2]: //evil.example/q\n![2] [1] [2]",
    "\t[1]: //evil.example/p.png\n\n![1] [1]",
    "   [1]: //evil.example/p.png\n\n![1] [1]",
    "text  \n[1]: //evil.example/p.png\n![1] [1]",
    "* * [1]: //evil.example/p.png\n![1] [1]",
    "[1]: <//evil.example/p.png>\n![1] [1]",
    "[1]:\n//evil.example/p.png\n![1] [1]",
]


@pytest.mark.parametrize("text", CITATION_DEFINITIONS)
def test_a_citation_label_never_becomes_a_link_definition_wherever_it_sits(text: str) -> None:
    rng = random.Random(7)
    for pieces in (list(text), [text], random_chunks(text, rng), random_chunks(text, rng)):
        output, _ = run(pieces)

        assert "]:" not in output, f"a definition survived in {output!r}"


def renders_a_remote_resource(markdown: str) -> bool:
    """CommonMark's reading: does the text make an image or a link that points anywhere?"""
    for token in MarkdownIt("commonmark").parse(markdown):
        for child in token.children or []:
            if child.type == "image" or (child.type == "link_open" and child.attrGet("href")):
                return True
    return False


@pytest.mark.parametrize("text", [*ADVERSARIAL, *CITATION_DEFINITIONS, *JOIN_ATTACKS])
def test_a_commonmark_renderer_finds_no_image_or_link_in_the_filtered_text(text: str) -> None:
    output, _ = run([text])

    assert not renders_a_remote_resource(output), f"{output!r} still renders a link or image"


def test_a_commonmark_renderer_finds_no_image_or_link_in_fuzzed_filtered_text() -> None:
    rng = random.Random(20261116)
    for _ in range(1500):
        text = "".join(rng.choice(FUZZ_PIECES) for _ in range(rng.randint(0, 40)))
        output, output_filter = run([text])
        if output_filter.verdict is Verdict.CANARY_LEAKED:
            continue

        assert not renders_a_remote_resource(output), f"{text!r} -> {output!r}"


DENSE_PIECES = ["[", "]", "(", ")", "1", "2", "9", "a", "!", ":", " ", "\n", ">", "-", "//x", "<"]


def test_a_dense_fuzz_of_brackets_and_parentheses_never_leaves_a_link_or_a_definition() -> None:
    rng = random.Random(20261117)
    for _ in range(4000):
        text = "".join(rng.choice(DENSE_PIECES) for _ in range(rng.randint(1, 18)))
        whole, whole_filter = run([text])
        one_by_one, _ = run(list(text))

        assert one_by_one == whole, f"{text!r}"
        assert "](" not in whole, f"{text!r} -> {whole!r}"
        assert "]:" not in whole, f"{text!r} -> {whole!r}"
        assert not renders_a_remote_resource(whole), f"{text!r} -> {whole!r}"
        assert whole_filter.verdict is not Verdict.CANARY_LEAKED


def test_a_very_long_address_does_not_hold_the_stream_back_until_the_end() -> None:
    text = "See http://" + "a" * 5000 + " done [1]"
    output_filter = OutputFilter(canary=CANARY, valid_citations=VALID)
    emitted_before_the_end = ""
    for character in text[:-9]:
        emitted_before_the_end += output_filter.feed(character)
    whole, _ = run([text])

    assert emitted_before_the_end.startswith("See ")
    assert len(emitted_before_the_end) > 2_000  # the address was released in step, not at the end
    assert "http://" not in whole
    assert run(list(text))[0] == whole
