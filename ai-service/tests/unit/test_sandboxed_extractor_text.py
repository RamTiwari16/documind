"""Non-ASCII text through the real child process (independent review of M2, round 2).

The child's stdout is a pipe whose text encoding depends on the platform (cp1252 on Windows, which
cannot carry Hindi) and no UTF-8 can carry a lone surrogate, which pypdf produces from a broken font
map. So the child writes ASCII-escaped JSON as bytes. These tests run the real `child.main` in a
real subprocess without `-X utf8`, so the platform's default encoding is what gets exercised.
"""

import sys
from typing import Any

from app.adapters.extraction.sandboxed import SandboxedExtractor

HINDI = "छुट्टी नीति"  # "leave policy"

# The real `main`, with the parser replaced by one that always yields the given first page.
FAKE_PARSER = (
    "import sys\n"
    "from app.adapters.extraction import child\n"
    "from app.core.chunking import PageText\n"
    "child.PypdfExtractor.extract = "
    "lambda self, data: [PageText(1, {text!a}), PageText(2, 'plain')]\n"
    "sys.exit(child.main(['child', '10', '1000', '0']))\n"
)


def _through_the_real_child(text: str) -> list[str]:
    command = [sys.executable, "-E", "-c", FAKE_PARSER.format(text=text)]
    options: dict[str, Any] = {
        "max_pages": 10,
        "max_chars": 1000,
        "timeout_seconds": 60.0,
        "command": command,
    }
    return [page.text for page in SandboxedExtractor(**options).extract(b"%PDF-")]


def test_hindi_text_survives_the_trip_through_the_child_on_every_platform() -> None:
    assert _through_the_real_child(HINDI) == [HINDI, "plain"]


def test_text_outside_the_basic_plane_survives_the_trip_through_the_child() -> None:
    text = "page \U0001f4c4 and \U00020bb7"

    assert _through_the_real_child(text) == [text, "plain"]


def test_a_lone_surrogate_becomes_a_replacement_character_not_a_failure() -> None:
    assert _through_the_real_child("\ud800B hello world") == ["�B hello world", "plain"]
