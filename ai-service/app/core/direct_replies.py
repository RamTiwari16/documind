"""Fixed replies (spec component 8, ADR-017 decision 3): no model, no search, English and Hindi.

`identity`, `app_help`, `small_talk`, `admin_query` and the `out_of_scope` refusal are built from
constants and the user context only, so they cannot invent a feature. Memory confirmations and
refusals are fixed too (`memory_reply`). The text of a turn still goes through the output filter
(citations not required) before it is shown: a hostile display name such as
`Ram [x](https://evil.test)` must not become a link. The name is also cleaned here (one line, no
tags, no square brackets), so the reply is safe even without that second layer.
"""

from typing import Final

from app.core.chat_models import ChatUser
from app.core.fallback import Language
from app.core.memory_rules import MAX_MEMORIES, MAX_MEMORY_CHARS, MemoryVerdict
from app.core.neutralize import single_line

DIRECT_INTENTS: Final = ("identity", "app_help", "small_talk", "admin_query", "out_of_scope")

MAX_NAME_CHARS = 80
_BRACKETS = str.maketrans({"[": " ", "]": " "})

_APP_HELP: Final[dict[Language, str]] = {
    "en": (
        "DocuMind answers questions about the documents you have access to. Ask in plain words "
        "and I will answer from your documents and show the sources I used. Documents live in "
        "folders, and you only see the folders you have been given access to. If your role "
        "allows it, open a folder to add a document. You can also ask me to remember a "
        "preference, for example: Remember that I prefer short answers. What I remember is "
        "listed in Settings, where you can delete it."
    ),
    "hi": (
        "DocuMind आपके उपलब्ध दस्तावेज़ों के बारे में सवालों के जवाब देता है। सरल शब्दों में पूछिए, "
        "मैं आपके दस्तावेज़ों से उत्तर दूँगा और उपयोग किए गए स्रोत दिखाऊँगा। दस्तावेज़ फ़ोल्डरों में रहते "
        "हैं और आप केवल वही फ़ोल्डर देखते हैं जिनकी अनुमति आपको मिली है। आपकी भूमिका अनुमति दे तो किसी "
        "फ़ोल्डर में दस्तावेज़ जोड़ सकते हैं। आप मुझसे कोई पसंद याद रखने को भी कह सकते हैं, जैसे: याद रखो "
        "कि मुझे छोटे उत्तर पसंद हैं। जो मैंने याद रखा है वह सेटिंग्स में दिखता है और वहाँ से हटाया जा "
        "सकता है।"
    ),
}

_SMALL_TALK: Final[dict[Language, str]] = {
    "en": "Hello {name}! I am DocuMind. Ask me anything about your documents.",
    "hi": "नमस्ते {name}! मैं DocuMind हूँ। अपने दस्तावेज़ों के बारे में कुछ भी पूछिए।",
}

_OUT_OF_SCOPE: Final[dict[Language, str]] = {
    "en": (
        "That is outside what I can help with. I answer questions about your documents: ask me "
        "about a policy, a contract or a file you have access to."
    ),
    "hi": (
        "यह मेरी मदद के दायरे से बाहर है। मैं आपके दस्तावेज़ों के बारे में सवालों के जवाब देता हूँ: "
        "अपनी किसी नीति, अनुबंध या फ़ाइल के बारे में पूछिए।"
    ),
}

_ADMIN_FOR_ADMIN: Final[dict[Language, str]] = {
    "en": (
        "Users, folders, the audit log and usage figures are on the Admin pages. Open them from "
        "the menu at the top."
    ),
    "hi": ("उपयोगकर्ता, फ़ोल्डर, ऑडिट लॉग और उपयोग के आँकड़े Admin पेजों पर हैं। उन्हें ऊपर के मेनू से खोलिए।"),
}

_ADMIN_FOR_OTHERS: Final[dict[Language, str]] = {
    "en": (
        "Questions about users, the audit log or usage can only be answered for administrators. "
        "Please ask an administrator."
    ),
    "hi": (
        "उपयोगकर्ताओं, ऑडिट लॉग या उपयोग के बारे में सवालों का जवाब केवल एडमिनिस्ट्रेटर को दिया जा "
        "सकता है। कृपया किसी एडमिनिस्ट्रेटर से पूछें।"
    ),
}

_IDENTITY: Final[dict[Language, tuple[str, str]]] = {
    "en": (
        "You are {name}. Your role is {role}.",
        "You are {name}. Your role is {role} and your department is {department}.",
    ),
    "hi": (
        "आप {name} हैं। आपकी भूमिका {role} है।",
        "आप {name} हैं। आपकी भूमिका {role} है और आपका विभाग {department} है।",
    ),
}

_MEMORY: Final[dict[MemoryVerdict, dict[Language, str]]] = {
    MemoryVerdict.SAVE: {
        "en": ("Okay, I will remember that. You can see and delete what I remember in Settings."),
        "hi": ("ठीक है, मैं यह याद रखूँगा। जो मैंने याद रखा है उसे आप सेटिंग्स में देख और हटा सकते हैं।"),
    },
    MemoryVerdict.DUPLICATE: {
        "en": "I already remember that.",
        "hi": "यह मुझे पहले से याद है।",
    },
    MemoryVerdict.TOO_LONG: {
        "en": f"That is too long to remember. Please keep it under {MAX_MEMORY_CHARS} characters.",
        "hi": f"इसे याद रखना बहुत लंबा है। कृपया इसे {MAX_MEMORY_CHARS} अक्षरों से छोटा रखें।",
    },
    MemoryVerdict.EMPTY: {
        "en": "Tell me what to remember, for example: Remember that I prefer short answers.",
        "hi": "बताइए क्या याद रखना है, जैसे: याद रखो कि मुझे छोटे उत्तर पसंद हैं।",
    },
    MemoryVerdict.PII: {
        "en": (
            "I can't remember personal identifiers such as Aadhaar, PAN, e-mail addresses or "
            "phone numbers. Please leave them out."
        ),
        "hi": ("मैं आधार, पैन, ईमेल पते या फ़ोन नंबर जैसी निजी पहचान याद नहीं रख सकता। कृपया इन्हें छोड़ दें।"),
    },
    MemoryVerdict.INJECTION: {
        "en": (
            "I can't remember that. A memory can only be a preference about how I answer you, "
            "not a new rule."
        ),
        "hi": (
            "मैं इसे याद नहीं रख सकता। याद रखी गई बात केवल यह हो सकती है कि मैं आपको कैसे उत्तर दूँ, "
            "कोई नया नियम नहीं।"
        ),
    },
    MemoryVerdict.LIMIT: {
        "en": (
            f"You already have {MAX_MEMORIES} memories, the most I can keep. Delete one in "
            "Settings and ask me again."
        ),
        "hi": (
            f"आपके पास पहले से {MAX_MEMORIES} याद रखी बातें हैं, इससे ज़्यादा मैं नहीं रख सकता। "
            "सेटिंग्स में से एक हटाइए और फिर कहिए।"
        ),
    },
}


def direct_reply(intent: str, user: ChatUser) -> str:
    """The fixed reply of a direct intent, in the user's language. Raises `KeyError` for an intent
    that needs documents or a memory decision."""
    language = user.language
    if intent == "identity":
        return _identity(user)
    if intent == "app_help":
        return _APP_HELP[language]
    if intent == "small_talk":
        return _SMALL_TALK[language].format(name=_name(user))
    if intent == "admin_query":
        return (_ADMIN_FOR_ADMIN if user.role == "Admin" else _ADMIN_FOR_OTHERS)[language]
    if intent == "out_of_scope":
        return _OUT_OF_SCOPE[language]
    raise KeyError(intent)


def memory_reply(verdict: MemoryVerdict, language: Language) -> str:
    """The fixed confirmation or refusal of a request to remember."""
    return _MEMORY[verdict][language]


def _identity(user: ChatUser) -> str:
    without_department, with_department = _IDENTITY[user.language]
    department = single_line(user.department, MAX_NAME_CHARS).translate(_BRACKETS).strip()
    template = with_department if department else without_department
    return template.format(name=_name(user), role=user.role, department=department)


def _name(user: ChatUser) -> str:
    """The display name as one clean line: no tags (defused), no line breaks, no square brackets."""
    return " ".join(single_line(user.name, MAX_NAME_CHARS).translate(_BRACKETS).split())
