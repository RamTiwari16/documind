"""Helpers for the PII tests (M5, spec component 15): Verhoeff numbers, fake detectors, a network
guard and the chunkings the stream masker has to be invariant under.

Nothing here is production code. The real `PresidioDetector` is used by the detector tests and a few
end-to-end tests (it runs locally and offline); the stream-masker mechanics use `RegexDetector`.
"""

import random
import re
import socket
from collections.abc import Iterator, Sequence
from dataclasses import dataclass, field
from itertools import chain

import pytest

from app.adapters.pii.base import PiiSpan

# ---- the placeholders (docs/plan/M5.md decision 8) -----------------------------------------------


def placeholder(entity: str) -> str:
    """The placeholder of an entity: its name between single angle quotation marks, so neither
    the markdown nor the HTML filter sees a bracket or a tag in it. Written as escapes to keep
    ambiguous characters out of the source."""
    return f"\u2039{entity}\u203a"


# ---- Verhoeff (the checksum of an Aadhaar number) ------------------------------------------------

_D = (
    (0, 1, 2, 3, 4, 5, 6, 7, 8, 9),
    (1, 2, 3, 4, 0, 6, 7, 8, 9, 5),
    (2, 3, 4, 0, 1, 7, 8, 9, 5, 6),
    (3, 4, 0, 1, 2, 8, 9, 5, 6, 7),
    (4, 0, 1, 2, 3, 9, 5, 6, 7, 8),
    (5, 9, 8, 7, 6, 0, 4, 3, 2, 1),
    (6, 5, 9, 8, 7, 1, 0, 4, 3, 2),
    (7, 6, 5, 9, 8, 2, 1, 0, 4, 3),
    (8, 7, 6, 5, 9, 3, 2, 1, 0, 4),
    (9, 8, 7, 6, 5, 4, 3, 2, 1, 0),
)
_P = (
    (0, 1, 2, 3, 4, 5, 6, 7, 8, 9),
    (1, 5, 7, 6, 2, 8, 3, 0, 9, 4),
    (5, 8, 0, 3, 7, 9, 6, 1, 4, 2),
    (8, 9, 1, 6, 0, 4, 3, 5, 2, 7),
    (9, 4, 5, 3, 1, 2, 6, 8, 7, 0),
    (4, 2, 8, 6, 5, 7, 3, 9, 0, 1),
    (2, 7, 9, 3, 8, 0, 6, 4, 1, 5),
    (7, 0, 4, 6, 9, 1, 3, 2, 5, 8),
)
_INV = (0, 4, 3, 2, 1, 5, 6, 7, 8, 9)


def verhoeff_check_digit(payload: str) -> str:
    """The digit that makes `payload + digit` pass the Verhoeff check."""
    checksum = 0
    for position, character in enumerate(reversed(payload)):
        checksum = _D[checksum][_P[(position + 1) % 8][int(character)]]
    return str(_INV[checksum])


def is_verhoeff_valid(number: str) -> bool:
    checksum = 0
    for position, character in enumerate(reversed(number)):
        checksum = _D[checksum][_P[position % 8][int(character)]]
    return checksum == 0


def aadhaar_number(payload: str) -> str:
    """A 12-digit number with a valid Verhoeff check digit (`payload` is the first 11 digits)."""
    assert len(payload) == 11
    assert payload.isdigit()
    return payload + verhoeff_check_digit(payload)


def spaced(number: str) -> str:
    return f"{number[:4]} {number[4:8]} {number[8:]}"


def hyphenated(number: str) -> str:
    return f"{number[:4]}-{number[4:8]}-{number[8:]}"


def random_aadhaar_numbers(count: int, *, seed: int = 2026) -> list[str]:
    """Valid numbers that start with 2 to 5 (so no mobile-number reading is possible)."""
    rng = random.Random(seed)
    numbers: list[str] = []
    while len(numbers) < count:
        payload = rng.choice("2345") + "".join(rng.choice("0123456789") for _ in range(10))
        numbers.append(aadhaar_number(payload))
    return numbers


# ---- detectors for the mechanics tests -----------------------------------------------------------

# Shapes of the four kinds of value, close enough to the real ones for the masker's mechanics: a
# value may hold spaces (Aadhaar, phone) and full stops (e-mail), which is what makes cutting a
# stream dangerous.
DEFAULT_PATTERNS: dict[str, str] = {
    "EMAIL": r"[\w.+-]+@[\w-]+(?:\.[\w-]+)+",
    "AADHAAR": r"(?<![\w-])\d{4} \d{4} \d{4}(?![\w-])",
    "PHONE": r"(?<![\w-])\d{5} \d{5}(?![\w-])",
    "PAN": r"(?<![\w-])[A-Z]{5}\d{4}[A-Z](?![\w-])",
}

EMAIL_VALUE = "ram.t@example.co.in"
AADHAAR_VALUE = "2345 6789 0124"
PHONE_VALUE = "98765 43210"
PAN_VALUE = "ABCPE1234F"
ALL_VALUES = (EMAIL_VALUE, AADHAAR_VALUE, PHONE_VALUE, PAN_VALUE)


@dataclass(slots=True)
class RegexDetector:
    """A detector made of regular expressions. Remembers every text it was asked about."""

    patterns: dict[str, str] = field(default_factory=lambda: dict(DEFAULT_PATTERNS))
    seen: list[str] = field(default_factory=list)

    def find(self, text: str) -> list[PiiSpan]:
        self.seen.append(text)
        spans = [
            PiiSpan(entity, match.start(), match.end())  # type: ignore[arg-type]
            for entity, pattern in self.patterns.items()
            for match in re.finditer(pattern, text)
        ]
        return sorted(spans, key=lambda span: (span.start, span.end, span.entity))


class BrokenDetector:
    """A detector that fails every time (the analyzer crashed, a model is missing)."""

    def find(self, text: str) -> list[PiiSpan]:
        raise RuntimeError("the detector is broken")


# ---- chunkings -----------------------------------------------------------------------------------


def random_chunks(text: str, rng: random.Random) -> list[str]:
    pieces: list[str] = []
    position = 0
    while position < len(text):
        size = rng.choice([1, 1, 2, 3, 5, 8, 13, 40, 120])
        pieces.append(text[position : position + size])
        position += size
    return pieces


def every_chunking(text: str, *, seed: int, random_runs: int) -> Iterator[list[str]]:
    """The text whole, one character at a time and `random_runs` random ways."""
    rng = random.Random(seed)
    yield [text]
    yield list(text)
    for _ in range(random_runs):
        yield random_chunks(text, rng)


def repeat_flat(pieces: Sequence[str], times: int) -> list[str]:
    return list(chain.from_iterable([pieces] * times))


# ---- no network ----------------------------------------------------------------------------------


class NetworkGuard:
    """Records, and refuses, every attempt to open a connection or resolve a name.

    A library that catches the refusal and falls back (tldextract does) still leaves its attempt in
    `attempts`, so a test can prove that nothing tried. Only for synchronous tests: on Windows the
    asyncio event loop connects a socket pair when it is created."""

    def __init__(self) -> None:
        self.attempts: list[str] = []
        self._patch = pytest.MonkeyPatch()

    def __enter__(self) -> "NetworkGuard":
        for owner, name in (
            (socket.socket, "connect"),
            (socket.socket, "connect_ex"),
            (socket, "create_connection"),
            (socket, "getaddrinfo"),
        ):
            self._patch.setattr(owner, name, self._refuse(name))
        return self

    def __exit__(self, *exc_info: object) -> None:
        self._patch.undo()

    def _refuse(self, name: str):  # type: ignore[no-untyped-def]
        def refuse(*args: object, **kwargs: object) -> None:
            self.attempts.append(f"socket.{name}")
            raise OSError("the network is blocked in unit tests")

        return refuse


@pytest.fixture(scope="module", autouse=True)
def no_network() -> Iterator[NetworkGuard]:
    """Import this into a test module (it is autouse there): nothing in the module may touch the
    network, including the construction of a detector."""
    with NetworkGuard() as guard:
        yield guard
    assert guard.attempts == [], f"a unit test tried to use the network: {guard.attempts}"
