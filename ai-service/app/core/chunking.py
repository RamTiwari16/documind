"""Splits extracted PDF pages into chunks of about `target_tokens` with about `overlap_ratio`
overlap (spec component 2).

Words, not characters, are the unit, so a chunk never cuts a word. A chunk ends at a sentence
end when one is close enough to the limit (at least 60% of it), which keeps most chunks
readable. The next chunk starts a little before the previous one ended (the overlap), so a fact
that straddles the boundary appears whole in one of them. Every chunk remembers the page where
it starts, which becomes the citation page. Output is deterministic: the same pages always give
the same chunks, which is what makes the idempotent Qdrant upsert possible.

Costs are counted in quarter tokens (see `tokens.py`), so "fits in the target" is exact integer
arithmetic and the estimate of the finished chunk text can never exceed the target.
"""

from bisect import bisect_right
from collections.abc import Sequence
from dataclasses import dataclass

from app.core.tokens import QUARTERS_PER_TOKEN, char_quarters, estimate_tokens

DEFAULT_TARGET_TOKENS = 500
DEFAULT_OVERLAP_RATIO = 0.15
MIN_FILL_RATIO = 0.6
# Latin, ellipsis, Devanagari danda and double danda, CJK full stop, full-width ? and ! (by code
# point, so no look-alike character sits in the source).
SENTENCE_ENDINGS = (".", "!", "?", "…", "।", "॥", "。", chr(0xFF1F), chr(0xFF01))


@dataclass(frozen=True, slots=True)
class PageText:
    number: int
    text: str


@dataclass(frozen=True, slots=True)
class Chunk:
    chunk_no: int
    page: int
    text: str
    tokens: int


@dataclass(frozen=True, slots=True)
class _Word:
    text: str
    page: int
    cost: int  # in quarter tokens, including the space that follows it
    ends_sentence: bool


def _split_long_word(word: str, budget: int) -> list[str]:
    """A "word" with no spaces (a long URL, a table without gaps) is cut into pieces that fit."""
    pieces: list[str] = []
    current: list[str] = []
    used = 0
    for character in word:
        cost = char_quarters(character)
        if used + cost > budget and current:
            pieces.append("".join(current))
            current, used = [], 0
        current.append(character)
        used += cost
    if current:
        pieces.append("".join(current))
    return pieces


def _words(pages: Sequence[PageText], limit: int) -> list[_Word]:
    words: list[_Word] = []
    for page in pages:
        for paragraph in page.text.replace("\r\n", "\n").replace("\r", "\n").split("\n\n"):
            tokens = paragraph.split()
            for index, token in enumerate(tokens):
                last_in_paragraph = index == len(tokens) - 1
                pieces = (
                    _split_long_word(token, budget=limit - 1)
                    if _cost(token) + 1 > limit
                    else [token]
                )
                for piece_index, piece in enumerate(pieces):
                    final_piece = piece_index == len(pieces) - 1
                    ends = final_piece and (last_in_paragraph or piece.endswith(SENTENCE_ENDINGS))
                    words.append(_Word(piece, page.number, _cost(piece) + 1, ends))
    return words


def _cost(text: str) -> int:
    return sum(char_quarters(character) for character in text)


def chunk_pages(
    pages: Sequence[PageText],
    *,
    target_tokens: int = DEFAULT_TARGET_TOKENS,
    overlap_ratio: float = DEFAULT_OVERLAP_RATIO,
) -> list[Chunk]:
    if target_tokens < 1:
        raise ValueError("The chunk target must be at least one token.")
    if not 0 <= overlap_ratio < 0.5:
        raise ValueError("The chunk overlap ratio must be at least 0 and below 0.5.")

    limit = target_tokens * QUARTERS_PER_TOKEN
    overlap = round(limit * overlap_ratio)
    words = _words(pages, limit)
    if not words:
        return []

    prefix = [0]
    for word in words:
        prefix.append(prefix[-1] + word.cost)

    chunks: list[Chunk] = []
    start = 0
    count = len(words)
    while start < count:
        end = (
            bisect_right(prefix, prefix[start] + limit) - 1
        )  # exclusive; at least start + 1 because every word fits
        if end < count:
            end = _prefer_sentence_end(words, prefix, start, end, limit)

        text = " ".join(word.text for word in words[start:end])
        chunks.append(Chunk(len(chunks), words[start].page, text, estimate_tokens(text)))
        if end >= count:
            break
        start = _next_start(prefix, start, end, overlap, limit)

    return chunks


def _prefer_sentence_end(
    words: list[_Word], prefix: list[int], start: int, end: int, limit: int
) -> int:
    floor = prefix[start] + int(limit * MIN_FILL_RATIO)
    for candidate in range(end, start, -1):
        if prefix[candidate] < floor:
            break
        if words[candidate - 1].ends_sentence:
            return candidate
    return end


def _next_start(prefix: list[int], start: int, end: int, overlap: int, limit: int) -> int:
    """Where the next chunk starts: back far enough to repeat `overlap`, never so far it stalls."""
    next_start = end
    if overlap > 0:
        for candidate in range(end - 1, start, -1):
            if prefix[end] - prefix[candidate] >= overlap:
                next_start = candidate
                break
    # If the word that did not fit would not fit after the overlap either, the next chunk would
    # repeat this one: drop the overlap.
    if next_start < end and end < len(prefix) - 1 and prefix[end + 1] - prefix[next_start] > limit:
        next_start = end
    return next_start
