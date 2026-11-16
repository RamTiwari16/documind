"""Makes untrusted text safe to put into a prompt (spec component 16, query path).

Two different things can go wrong when text from a document, a user or a model is pasted into a
prompt, and both are handled here:

1. *Invisible characters.* Format characters (zero-width, bidi controls, the soft hyphen, the
   Unicode tag block U+E0000..E007F that mirrors ASCII invisibly), variation selectors, control
   characters, private-use and a few blank "filler" letters show nothing to a person but can carry
   a whole sentence to a model, or split a word so a text match misses it. They are removed.
2. *Delimiters.* The prompt wraps chunks in `<documents>`; a chunk containing `</documents>`
   could end the data section early and make the rest read like instructions. Every angle bracket
   (and its full-width and small-form look-alikes) is replaced by a single guillemet, so no chunk
   can contain a tag at all. Prose that mentions `<` or `>` stays readable, but it is changed on
   purpose: a chunk that says `a < b` reaches the model with a single guillemet (U+2039) in
   place of the `<`, and code or comparisons quoted from a document lose their exact characters.
   That is the price of making a forged `</documents>` impossible; answers about such text may
   quote the guillemet.

Zero-width (non-)joiners are kept between Indic letters, where they are part of the spelling.

Nothing here decides who may see what: permissions are applied before retrieval, outside the LLM.

Code points are written as numbers on purpose: an invisible or look-alike character typed into the
source would be invisible to a reviewer too.
"""

import re
import unicodedata

_KEEP_CONTROLS = frozenset({0x0A, 0x09})  # newline, tab
# Line and paragraph separator, NEL and carriage return all become a plain newline.
_LINE_SEPARATORS = {chr(code): "\n" for code in (0x2028, 0x2029, 0x85, 0x0D)}

# Letters and marks that render as nothing (or as blanks) but are not in category Cf: the combining
# grapheme joiner, Hangul fillers, Khmer inherent vowels, Mongolian vowel separator, braille blank.
_BLANK_LOOKALIKES = frozenset(
    chr(code) for code in (0x034F, 0x115F, 0x1160, 0x17B4, 0x17B5, 0x180E, 0x2800, 0x3164, 0xFFA0)
)

# Variation selectors (U+FE00..FE0F and U+E0100..E01EF) are category Mn, not Cf.
# ASCII control characters other than tab and newline (carriage return is turned into a newline).
_ASCII_CONTROLS = re.compile(
    "[" + chr(0) + "-" + chr(8) + chr(0x0B) + "-" + chr(0x1F) + chr(0x7F) + "]"
)
_VARIATION_SELECTORS = re.compile(f"[{chr(0xFE00)}-{chr(0xFE0F)}{chr(0xE0100)}-{chr(0xE01EF)}]")

ZWNJ = chr(0x200C)  # zero width non-joiner
ZWJ = chr(0x200D)  # zero width joiner

OPENING_GUILLEMET = chr(0x2039)
CLOSING_GUILLEMET = chr(0x203A)

_WHITESPACE = re.compile(r"\s+")


def _is_invisible(character: str) -> bool:
    if character in _BLANK_LOOKALIKES:
        return True
    category = unicodedata.category(character)
    if category == "Cc":
        return ord(character) not in _KEEP_CONTROLS and character not in _LINE_SEPARATORS
    return category in ("Cf", "Cs", "Co")


def _is_indic(character: str) -> bool:
    return 0x0900 <= ord(character) <= 0x0DFF  # Devanagari to Malayalam


def _is_joiner_inside_a_word(text: str, index: int) -> bool:
    """ZWNJ and ZWJ between two Indic characters change how the word is drawn and spelt (Hindi
    conjuncts and half forms); stripped, a Hindi chunk reads wrong. Between anything else they
    hide nothing worth keeping, so they go with the other format characters."""
    if text[index] not in (ZWNJ, ZWJ) or index == 0 or index + 1 >= len(text):
        return False
    return _is_indic(text[index - 1]) and _is_indic(text[index + 1])


def strip_invisible(text: str, *, keep_indic_joiners: bool = False) -> str:
    """The text without invisible characters; line separators become a plain newline.

    `keep_indic_joiners` keeps ZWNJ/ZWJ between Indic letters. It is for text that is shown to the
    model (documents, history). It is off for the model's own output: the output filter must give
    the same result however the text is cut into pieces, and "is the next character Indic" is not
    known at the end of a piece."""
    if text.isascii() and not _ASCII_CONTROLS.search(text):
        return text  # the common case (English answers) needs no character-by-character walk
    kept: list[str] = []
    for index, character in enumerate(text):
        replacement = _LINE_SEPARATORS.get(character)
        if replacement is not None:
            kept.append(replacement)
        elif (keep_indic_joiners and _is_joiner_inside_a_word(text, index)) or not _is_invisible(
            character
        ):
            kept.append(character)
    return _VARIATION_SELECTORS.sub("", "".join(kept))


def _angle_bracket(character: str) -> str | None:
    if character in "<>":
        return character
    if character.isascii():
        return None
    folded = unicodedata.normalize("NFKC", character)
    return folded if folded in ("<", ">") else None


def defuse_tags(text: str) -> str:
    """Replaces every `<` and `>` (also full-width and small-form ones) with a guillemet."""
    if text.isascii() and "<" not in text and ">" not in text:
        return text
    pieces: list[str] = []
    for character in text:
        bracket = _angle_bracket(character)
        if bracket is None:
            pieces.append(character)
        else:
            pieces.append(OPENING_GUILLEMET if bracket == "<" else CLOSING_GUILLEMET)
    return "".join(pieces)


def neutralize_text(text: str) -> str:
    """Multi-line untrusted text (a chunk, a history message) for the body of a prompt."""
    return defuse_tags(strip_invisible(text, keep_indic_joiners=True))


def single_line(text: str, max_chars: int) -> str:
    """A short untrusted value (a name, a file name, a memory) as one clean line of at most
    `max_chars` characters, so it can never start a new line of instructions."""
    cleaned = _WHITESPACE.sub(" ", neutralize_text(text)).strip()
    return cleaned[:max_chars].rstrip()
