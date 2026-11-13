"""A local token estimate (no model download, no network).

Measured against the real tokenizer of the e5 embedding model, which reads at most 512 tokens and
silently drops everything after that. ASCII letters and spaces cost about a quarter of a token
(English averages about four characters per token). Devanagari and other non-ASCII characters
cost about half a token. ASCII digits and punctuation cost about one whole token each: a table of
figures or a URL splits into many single-character pieces. The estimate is deliberately on the
high side, so that a chunk "of about 500 tokens" stays under 512 for rate tables and links.
Measured with the real tokenizer on generated text: English, Hindi, numeric tables, digit runs,
URLs, hex strings, code, punctuation and mixed text stayed under 512 (largest 485; tables reached
569 and URLs 637 before this). NOT covered: random lowercase strings (email lists, base64, up to
1016 real tokens) and non-Latin, non-Devanagari scripts (CJK, Arabic, Cyrillic, Thai, emoji and
accented Latin, up to about 990), where about 1 token per character means a chunk can exceed 512
and e5 drops its tail. Counting with the real tokenizer in the worker would remove the guess.
Chunking uses it now; the context budget of M3 uses the same function.
"""

QUARTERS_PER_TOKEN = 4
LETTER_QUARTERS = 1
OTHER_QUARTERS = 2
SYMBOL_QUARTERS = 4


def char_quarters(character: str) -> int:
    """Cost of one character in quarter tokens."""
    if not character.isascii():
        return OTHER_QUARTERS
    return LETTER_QUARTERS if character.isalpha() or character.isspace() else SYMBOL_QUARTERS


def text_quarters(text: str) -> int:
    return sum(char_quarters(character) for character in text)


def estimate_tokens(text: str) -> int:
    quarters = text_quarters(text)
    return (quarters + QUARTERS_PER_TOKEN - 1) // QUARTERS_PER_TOKEN
