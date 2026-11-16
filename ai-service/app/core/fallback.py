"""The fixed texts of spec component 17: "not found", a polite refusal and friendly errors.

They are constants, never built from the question, a document or an exception, so they can be
shown to the user, compared with the model's output and tested exactly. The "not found" message
is also the text the system prompt tells the model to answer with (rule 1), and the output filter
accepts exactly these texts as an answer without citations.
"""

import re
import string
from typing import Literal

Language = Literal["en", "hi"]

NOT_FOUND: dict[Language, str] = {
    "en": (
        "I could not find this in the documents you have access to. "
        "Try rephrasing your question or naming the document you mean."
    ),
    "hi": (
        "मुझे यह जानकारी आपके उपलब्ध दस्तावेज़ों में नहीं मिली। "
        "कृपया अपना प्रश्न दूसरे शब्दों में पूछें या दस्तावेज़ का नाम बताएं।"
    ),
}

REFUSAL: dict[Language, str] = {
    "en": "I can't help with that request. You can ask me about your documents instead.",
    "hi": "मैं इस अनुरोध में मदद नहीं कर सकता। आप मुझसे अपने दस्तावेज़ों के बारे में पूछ सकते हैं।",
}

ERROR_MESSAGES: dict[str, dict[Language, str]] = {
    "llm_unavailable": {
        "en": "The assistant is not available right now. Please try again in a moment.",
        "hi": "सहायक अभी उपलब्ध नहीं है। कृपया थोड़ी देर बाद फिर कोशिश करें।",
    },
    "llm_timeout": {
        "en": "The assistant took too long to answer. Please try again.",
        "hi": "सहायक को उत्तर देने में बहुत समय लगा। कृपया फिर कोशिश करें।",
    },
    "answer_blocked": {
        "en": "This answer could not be shown because it failed a safety check.",
        "hi": "यह उत्तर सुरक्षा जाँच में विफल होने के कारण दिखाया नहीं जा सका।",
    },
    "canary_leaked": {
        "en": "This answer could not be shown because it failed a safety check.",
        "hi": "यह उत्तर सुरक्षा जाँच में विफल होने के कारण दिखाया नहीं जा सका।",
    },
    "internal_error": {
        "en": "Something went wrong on our side. Please try again.",
        "hi": "हमारी ओर से कुछ गड़बड़ हो गई। कृपया फिर कोशिश करें।",
    },
}

ERROR_CODES = tuple(ERROR_MESSAGES)

_NORMALISE_SPACE = re.compile(r"\s+")
_QUOTES_AND_STOPS = string.whitespace + "".join(
    chr(code) for code in (0x22, 0x27, 0x60, 0x201C, 0x201D, 0x2018, 0x2019, 0x2E, 0x964)
)


def not_found_message(language: Language) -> str:
    return NOT_FOUND[language]


def refusal_message(language: Language) -> str:
    return REFUSAL[language]


def error_message(code: str, language: Language) -> str:
    return ERROR_MESSAGES.get(code, ERROR_MESSAGES["internal_error"])[language]


def _canonical(text: str) -> str:
    return _NORMALISE_SPACE.sub(" ", text).strip(_QUOTES_AND_STOPS).casefold()


_KNOWN_NOT_FOUND = frozenset(_canonical(text) for text in NOT_FOUND.values())


def is_not_found_answer(text: str) -> bool:
    """True when `text` is the fixed "not found" message (in any language; quotes, a final full
    stop and spacing do not matter), which is what the model is told to reply with."""
    return _canonical(text) in _KNOWN_NOT_FOUND
