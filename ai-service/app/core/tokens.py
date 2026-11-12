"""A local token estimate (no model download, no network).

ASCII characters cost about a quarter of a token (English averages about four characters per
token) and every other character about half a token (Devanagari and other scripts split into
many short pieces). The estimate is deliberately on the high side for non-English text, so a
chunk "of about 500 tokens" stays under the 512-token limit of the e5 embedding model.
Chunking uses it now; the context budget of M3 uses the same function.
"""

QUARTERS_PER_TOKEN = 4
ASCII_QUARTERS = 1
OTHER_QUARTERS = 2


def char_quarters(character: str) -> int:
    """Cost of one character in quarter tokens."""
    return ASCII_QUARTERS if ord(character) < 128 else OTHER_QUARTERS


def text_quarters(text: str) -> int:
    ascii_chars = sum(1 for character in text if ord(character) < 128)
    return ascii_chars * ASCII_QUARTERS + (len(text) - ascii_chars) * OTHER_QUARTERS


def estimate_tokens(text: str) -> int:
    quarters = text_quarters(text)
    return (quarters + QUARTERS_PER_TOKEN - 1) // QUARTERS_PER_TOKEN
