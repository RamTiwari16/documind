"""Spec component 2: chunks of about 500 tokens with about 15% overlap, keeping page numbers."""

from itertools import pairwise

import pytest

from app.core.chunking import Chunk, PageText, chunk_pages
from app.core.tokens import estimate_tokens

TARGET = 100


def _sentences(prefix: str, count: int, words_per_sentence: int = 12) -> str:
    """Unique words (so overlaps are found exactly), a full stop every few words."""
    words: list[str] = []
    for i in range(count):
        word = f"{prefix}{i:05d}"
        if (i + 1) % words_per_sentence == 0:
            word += "."
        words.append(word)
    return " ".join(words)


def _words(chunk: Chunk) -> list[str]:
    return chunk.text.split()


def _overlap_words(previous: Chunk, current: Chunk) -> int:
    before, after = _words(previous), _words(current)
    for size in range(min(len(before), len(after)), 0, -1):
        if before[-size:] == after[:size]:
            return size
    return 0


def test_blank_pages_produce_no_chunks() -> None:
    pages = [PageText(1, ""), PageText(2, "  \n\t "), PageText(3, "\n\n")]

    assert chunk_pages(pages) == []


def test_no_pages_produce_no_chunks() -> None:
    assert chunk_pages([]) == []


def test_a_short_text_is_one_chunk_on_its_page() -> None:
    chunks = chunk_pages([PageText(3, "Leave policy. Employees get 20 days.")])

    assert chunks == [
        Chunk(chunk_no=0, page=3, text="Leave policy. Employees get 20 days.", tokens=10)
    ]


def test_whitespace_and_line_breaks_are_normalised() -> None:
    chunks = chunk_pages([PageText(1, "first   line\nsecond\n\n  third\tword")])

    assert chunks[0].text == "first line second third word"


def test_no_chunk_is_larger_than_the_target() -> None:
    chunks = chunk_pages([PageText(1, _sentences("w", 3000))], target_tokens=TARGET)

    assert len(chunks) > 10
    assert all(chunk.tokens <= TARGET for chunk in chunks)
    assert all(chunk.tokens == estimate_tokens(chunk.text) for chunk in chunks)


def test_chunks_are_filled_close_to_the_target() -> None:
    chunks = chunk_pages([PageText(1, _sentences("w", 3000))], target_tokens=TARGET)

    assert all(chunk.tokens >= 0.6 * TARGET for chunk in chunks[:-1])


def test_consecutive_chunks_overlap_by_about_fifteen_percent() -> None:
    chunks = chunk_pages(
        [PageText(1, _sentences("w", 3000))], target_tokens=TARGET, overlap_ratio=0.15
    )

    for previous, current in pairwise(chunks):
        overlap = estimate_tokens(" ".join(_words(previous)[-_overlap_words(previous, current) :]))
        assert 0.10 * TARGET <= overlap <= 0.25 * TARGET


def test_no_text_is_lost() -> None:
    text = _sentences("w", 1000)

    chunks = chunk_pages([PageText(1, text)], target_tokens=TARGET)

    covered = {word for chunk in chunks for word in _words(chunk)}
    assert covered == set(text.split())


def test_each_chunk_keeps_the_page_where_it_starts() -> None:
    pages = [PageText(n, _sentences(f"p{n}x", 150)) for n in (1, 2, 3)]
    page_of_word = {word: page.number for page in pages for word in page.text.split()}

    chunks = chunk_pages(pages, target_tokens=TARGET)

    assert {chunk.page for chunk in chunks} == {1, 2, 3}
    assert all(chunk.page == page_of_word[_words(chunk)[0]] for chunk in chunks)


def test_chunk_numbers_run_from_zero_without_gaps() -> None:
    chunks = chunk_pages([PageText(1, _sentences("w", 500))], target_tokens=TARGET)

    assert [chunk.chunk_no for chunk in chunks] == list(range(len(chunks)))


def test_chunking_is_deterministic() -> None:
    pages = [PageText(1, _sentences("a", 400)), PageText(2, _sentences("b", 400))]

    assert chunk_pages(pages, target_tokens=TARGET) == chunk_pages(pages, target_tokens=TARGET)


def test_chunks_end_at_a_sentence_end_when_one_is_near() -> None:
    chunks = chunk_pages([PageText(1, _sentences("w", 1000))], target_tokens=TARGET)

    assert all(chunk.text.endswith(".") for chunk in chunks[:-1])


def test_a_very_long_unbroken_string_is_split() -> None:
    chunks = chunk_pages([PageText(1, "x" * 10_000)], target_tokens=TARGET)

    assert len(chunks) > 1
    assert all(chunk.tokens <= TARGET for chunk in chunks)
    assert "".join(chunk.text for chunk in chunks).count("x") >= 10_000


def test_hindi_text_respects_the_target_too() -> None:
    text = " ".join(f"शब्द{i}" for i in range(2000))

    chunks = chunk_pages([PageText(1, text)], target_tokens=TARGET)

    assert len(chunks) > 10
    assert all(chunk.tokens <= TARGET for chunk in chunks)


def test_the_default_target_is_about_five_hundred_tokens() -> None:
    chunks = chunk_pages([PageText(1, _sentences("w", 6000))])

    assert max(chunk.tokens for chunk in chunks) <= 500
    assert chunks[0].tokens >= 300


@pytest.mark.parametrize(
    ("target", "ratio"),
    [(0, 0.15), (-5, 0.15), (100, -0.1), (100, 0.5), (100, 0.9)],
)
def test_nonsense_settings_are_rejected(target: int, ratio: float) -> None:
    with pytest.raises(ValueError, match="chunk"):
        chunk_pages([PageText(1, "text")], target_tokens=target, overlap_ratio=ratio)
