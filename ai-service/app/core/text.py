"""Small text clean-ups shared by the extraction adapters and the sandbox's parent."""

import re

_LONE_SURROGATE = re.compile("[\ud800-\udfff]")


def scrub_surrogates(text: str) -> str:
    """Replaces lone UTF-16 surrogates with U+FFFD.

    pypdf decodes broken font maps with `surrogatepass`, so a page can contain a lone surrogate
    (for example U+D800 from a faulty ToUnicode map). Python keeps it, but nothing downstream can
    encode it: UTF-8 refuses it, so JSON written as UTF-8, Qdrant and the embedder would all fail on
    it. A valid pair never reaches here as two separate characters, so only real strays are changed.
    """
    return _LONE_SURROGATE.sub("�", text)


def utf16_length(text: str) -> int:
    """The length of `text` in UTF-16 code units, which is what .NET's `string.Length` counts: a
    character outside the Basic Multilingual Plane (an emoji) is two units, one code point."""
    return len(text) + sum(1 for character in text if ord(character) > 0xFFFF)


def cap_utf16(text: str, limit: int) -> str:
    """`text` cut to at most `limit` UTF-16 code units, never in the middle of a pair."""
    if utf16_length(text) <= limit:
        return text
    used = 0
    for index, character in enumerate(text):
        used += 2 if ord(character) > 0xFFFF else 1
        if used > limit:
            return text[:index]
    return text
