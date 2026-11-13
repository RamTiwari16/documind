"""A local token estimate (no model download, no network).

ASCII letters and spaces cost about a quarter of a token (English averages about four characters
per token). Digits and punctuation cost about half a token: tables of figures (circulars, rate
cards) split into many short pieces, as do Devanagari and other scripts, which cost the same as
every other non-ASCII character. The estimate is deliberately on the high side, so a chunk "of
about 500 tokens" stays under the 512-token limit of the e5 embedding model, which silently drops
everything after it.
Chunking uses it now; the context budget of M3 uses the same function.
"""

QUARTERS_PER_TOKEN = 4
ASCII_QUARTERS = 1
OTHER_QUARTERS = 2


def char_quarters(character: str) -> int:
    """Cost of one character in quarter tokens."""
    cheap = character.isascii() and (character.isalpha() or character.isspace())
    return ASCII_QUARTERS if cheap else OTHER_QUARTERS


def text_quarters(text: str) -> int:
    return sum(char_quarters(character) for character in text)


def estimate_tokens(text: str) -> int:
    quarters = text_quarters(text)
    return (quarters + QUARTERS_PER_TOKEN - 1) // QUARTERS_PER_TOKEN
