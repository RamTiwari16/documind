"""M6 review round 1: the cross-stack tool contract, pinned in ONE place.

The .NET side has its own copy of these numbers and names (docs/plan/M6.md). If one side changes and
the other does not, a legal value gets cut, a call is refused or a status is not understood; this
file is where a drift on the Python side fails a test. Change a line here only together with the
.NET side.
"""

import re
import typing

from app.adapters.tools.http_executor import (
    CORRELATION_HEADER,
    KEY_HEADER,
    MAX_TIMEOUT_SECONDS,
    TOKEN_HEADER,
    TOOL_PATHS,
)
from app.core import tools
from app.core.chat_models import ToolEventStatus
from app.core.tool_loop import MAX_ITERATIONS
from app.core.tools import TOOL_DEFINITIONS, TOOL_NAMES

FIVE_TOOLS = (
    "list_my_folders",
    "search_files",
    "get_document_info",
    "summarize_document",
    "get_audit_stats",
)


def test_the_five_tool_names_are_one_table_everywhere() -> None:
    assert FIVE_TOOLS == TOOL_NAMES
    assert tuple(TOOL_DEFINITIONS) == FIVE_TOOLS
    assert dict(TOOL_PATHS) == {name: f"/internal/tools/{name}" for name in FIVE_TOOLS}
    for name in FIVE_TOOLS:  # the pattern the .NET relay accepts for a `tool` event name
        assert re.fullmatch(r"[a-z_]{1,40}", name)


def test_the_argument_names_the_tools_take() -> None:
    assert {name: definition.arguments for name, definition in TOOL_DEFINITIONS.items()} == {
        "list_my_folders": (),
        "search_files": ("nameQuery", "folderId"),
        "get_document_info": ("documentId",),
        "summarize_document": ("documentId",),
        "get_audit_stats": ("from", "to"),
    }


def test_the_caps_match_the_net_side() -> None:
    assert tools.MAX_FOLDERS == 50
    assert tools.MAX_FILES == 10
    assert tools.MAX_TOP_FLAGS == 10
    assert tools.MAX_NAME_QUERY_CHARS == 100
    assert tools.MAX_STRING_CHARS == 200  # every string of a result
    assert tools.MAX_RESULT_CHARS == 8_000  # the whole result, as one line of JSON


def test_the_limits_of_the_loop_match_the_spec() -> None:
    assert MAX_ITERATIONS == 3  # spec 5.2
    assert MAX_TIMEOUT_SECONDS == 10.0  # spec 5.2


def test_the_status_vocabulary_of_the_tool_event() -> None:
    assert set(typing.get_args(ToolEventStatus)) == {"running", "ok", "denied", "error"}


def test_the_header_names() -> None:
    assert (KEY_HEADER, TOKEN_HEADER, CORRELATION_HEADER) == (
        "X-Internal-Api-Key",
        "X-Context-Token",
        "X-Correlation-Id",
    )
