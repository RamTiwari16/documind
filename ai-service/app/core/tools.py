"""The five read-only tools (spec 5.2, docs/plan/M6.md): who may be offered which, what arguments
they take, and how a result is made safe before it can reach a prompt.

Three rules, each with tests:

* **Offering is the first gate.** The tools offered in a turn are the per-intent pool intersected
  with `allowedTools` (and `get_audit_stats` only for an Admin). A tool that is not offered is not
  in the prompt, not in the schema enum and, if a model names it anyway, not callable. .NET checks
  again.
* **Nothing the model writes is used as it is.** Arguments are validated strictly (a GUID, a length,
  a date; no unknown or extra field) and refused, never repaired: a `documentId` goes to .NET
  exactly as the model typed it or not at all. A refusal says which rule failed, never the value.
* **A tool result is untrusted text.** A file name can say "ignore the rules". Only the fields of
  the contract survive, every string is cut, cleaned and stripped of angle brackets (so it cannot
  close the fence it is put in) and of square brackets (so it cannot be a markdown link or a `[n]`
  citation), every list is cut to its cap, and the whole is bounded.

Pure: no I/O, no model, no adapter."""

import json
import re
import unicodedata
from collections.abc import Iterable, Mapping
from dataclasses import dataclass
from datetime import date
from typing import Any, Final

from app.core.neutralize import single_line
from app.core.text import utf16_length

TOOL_NAMES: Final = (
    "list_my_folders",
    "search_files",
    "get_document_info",
    "summarize_document",
    "get_audit_stats",
)
ADMIN_ONLY_TOOLS: Final = frozenset({"get_audit_stats"})

# Which tools an intent may use (docs/plan/M6.md). Everything else never enters the tool loop.
INTENT_TOOL_POOL: Final[Mapping[str, tuple[str, ...]]] = {
    "file_lookup": ("list_my_folders", "search_files", "get_document_info"),
    "document_summary": ("search_files", "summarize_document"),
    "admin_query": ("get_audit_stats",),
}

# The caps of the contract. .NET cuts a list to these sizes and a string to 200 characters; Python
# cuts again (it does not trust it) to exactly the same numbers, so a legal value is never cut and
# flagged `tool_result_truncated`. `tests/unit/test_tool_contract.py` pins them all in one place.
MAX_FOLDERS: Final = 50
MAX_FILES: Final = 10
MAX_TOP_FLAGS: Final = 10
MAX_BY_TOOL: Final = 10
MAX_NAME_QUERY_CHARS: Final = 100  # an ARGUMENT (what the model may ask for), not a result string
MAX_STRING_CHARS: Final = 200  # every string of a result
MAX_RESULT_CHARS: Final = 8_000

_GUID = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
_DATE = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}")  # ASCII digits only (not `\d`)
_BAD_CHARACTER_CATEGORIES: Final = frozenset({"Cc", "Cf", "Cs", "Co", "Zl", "Zp"})
_BRACKETS = str.maketrans({"[": "(", "]": ")"})


@dataclass(frozen=True, slots=True)
class ToolDefinition:
    """What the model is told about a tool. The text is fixed here (never built from user data)."""

    name: str
    description: str
    arguments: tuple[str, ...]  # wire names, in the order the prompt lists them
    required: tuple[str, ...] = ()


TOOL_DEFINITIONS: Final[Mapping[str, ToolDefinition]] = {
    definition.name: definition
    for definition in (
        ToolDefinition(
            "list_my_folders",
            "Lists the folders the user can read. Takes no arguments.",
            (),
        ),
        ToolDefinition(
            "search_files",
            "Finds files whose name contains some text, in the folders the user can read. "
            "nameQuery is the text to look for (1 to 100 characters). folderId is optional: "
            "a folder id from an earlier tool result.",
            ("nameQuery", "folderId"),
            ("nameQuery",),
        ),
        ToolDefinition(
            "get_document_info",
            "Gives the status, size, number of chunks and upload date of one file. documentId is "
            "a file id from an earlier tool result.",
            ("documentId",),
            ("documentId",),
        ),
        ToolDefinition(
            "summarize_document",
            "Finds out whether one file is ready to be summarised and, if so, summarises it. "
            "documentId is a file id from an earlier tool result.",
            ("documentId",),
            ("documentId",),
        ),
        ToolDefinition(
            "get_audit_stats",
            "Gives usage figures of the audit log: counts only, no names and no texts. from and to "
            "are optional dates written YYYY-MM-DD (the default is the last 7 days, at most 90).",
            ("from", "to"),
        ),
    )
}


def offered_tools(intent: str, allowed_tools: Iterable[str], role: str) -> tuple[str, ...]:
    """The tools this turn may use: the intent's pool, in its order, that are also in
    `allowed_tools`. A name that is not one of the five is ignored; `get_audit_stats` is dropped for
    anyone who is not an Admin whatever the list says (defence in depth: .NET builds the list)."""
    pool = INTENT_TOOL_POOL.get(intent, ())
    allowed = set(allowed_tools)
    return tuple(
        name
        for name in pool
        if name in allowed and (role == "Admin" or name not in ADMIN_ONLY_TOOLS)
    )


# ---- arguments ----------------------------------------------------------------------------------


class ToolArgumentError(ValueError):
    """An argument was refused. `reason` is a fixed code; the message never holds the value."""

    def __init__(self, reason: str) -> None:
        super().__init__(reason)
        self.reason = reason


def is_guid(value: object) -> bool:
    return isinstance(value, str) and _GUID.fullmatch(value) is not None


def _check_name_query(value: str) -> None:
    if not value.strip():
        raise ToolArgumentError("empty_text")
    if utf16_length(value) > MAX_NAME_QUERY_CHARS:  # .NET counts UTF-16 units
        raise ToolArgumentError("text_too_long")
    if any(unicodedata.category(character) in _BAD_CHARACTER_CATEGORIES for character in value):
        raise ToolArgumentError("bad_characters")


def _check_guid(value: str) -> None:
    if not is_guid(value):
        raise ToolArgumentError("not_a_guid")


def _parse_date(value: str) -> date:
    if _DATE.fullmatch(value) is None:
        raise ToolArgumentError("not_a_date")
    try:
        return date(int(value[:4]), int(value[5:7]), int(value[8:]))
    except ValueError as exc:
        raise ToolArgumentError("not_a_date") from exc


_CHECKS = {
    "nameQuery": _check_name_query,
    "folderId": _check_guid,
    "documentId": _check_guid,
    "from": _parse_date,
    "to": _parse_date,
}


def validate_arguments(name: str, arguments: Mapping[str, object]) -> dict[str, str]:
    """The arguments of a call, exactly as given, or `ToolArgumentError`.

    Refused: an unknown tool; a field the tool does not have (an extra one, another tool's, one with
    another letter case); a value that is not a string; a missing required argument; a name query
    that is blank, over 100 characters or holds a control or invisible character; an id that is not
    a
    GUID in the 8-4-4-4-12 form; a date that is not a real YYYY-MM-DD one; a range that ends before
    it starts. Nothing is trimmed, lower-cased or re-formatted."""
    definition = TOOL_DEFINITIONS.get(name)
    if definition is None:
        raise ToolArgumentError("unknown_tool")
    for key, value in arguments.items():
        if key not in definition.arguments:
            raise ToolArgumentError("unknown_field")
        if not isinstance(value, str):
            raise ToolArgumentError("not_a_string")
    for key in definition.required:
        if key not in arguments:
            raise ToolArgumentError("missing_argument")
    checked: dict[str, str] = {}
    parsed_dates: dict[str, date] = {}
    for key, value in arguments.items():
        check = _CHECKS[key]
        outcome: Any = check(str(value))
        if isinstance(outcome, date):
            parsed_dates[key] = outcome
        checked[key] = str(value)
    if (
        "from" in parsed_dates
        and "to" in parsed_dates
        and parsed_dates["to"] < parsed_dates["from"]
    ):
        raise ToolArgumentError("range_reversed")
    return checked


# ---- results ------------------------------------------------------------------------------------


class ToolResultError(ValueError):
    """A result is not the shape the contract promises (never holds the result)."""


@dataclass(frozen=True, slots=True)
class FormattedResult:
    text: str  # one line of compact JSON, safe to put between `<tool_results>` tags
    truncated: bool  # something was cut to its cap
    data: dict[str, Any]  # the same content as a value, for the code (never the raw result)


class _Cut:
    """Projects an untrusted value onto the fields of the contract and remembers if it cut any."""

    def __init__(self) -> None:
        self.truncated = False

    def text(self, value: object, limit: int) -> str | None:
        if not isinstance(value, str):
            return None
        cleaned = single_line(value, 100_000)
        if len(cleaned) > limit:
            cleaned = cleaned[:limit].rstrip()
            self.truncated = True
        # No square brackets: a name cannot be a markdown link or a `[n]` citation marker.
        return cleaned.translate(_BRACKETS)

    @staticmethod
    def guid(value: object) -> str | None:
        return value if isinstance(value, str) and _GUID.fullmatch(value) else None

    @staticmethod
    def integer(value: object) -> int | None:
        if isinstance(value, bool) or not isinstance(value, int) or not 0 <= value < 10**12:
            return None
        return value

    @staticmethod
    def flag(value: object) -> bool | None:
        return value if isinstance(value, bool) else None

    def items(self, value: object, cap: int) -> list[Any] | None:
        if not isinstance(value, list):
            return None
        if len(value) > cap:
            self.truncated = True
        return value[:cap]


def _put(target: dict[str, Any], key: str, value: object) -> None:
    if value is not None:
        target[key] = value


def _list_my_folders(result: Mapping[str, Any], cut: _Cut) -> dict[str, Any]:
    folders = cut.items(result.get("folders"), MAX_FOLDERS)
    if folders is None:
        raise ToolResultError("folders is not a list")
    kept: list[dict[str, Any]] = []
    for item in folders:
        if not isinstance(item, dict) or (folder_id := cut.guid(item.get("id"))) is None:
            continue
        entry: dict[str, Any] = {"id": folder_id}
        _put(entry, "name", cut.text(item.get("name"), MAX_STRING_CHARS))
        _put(entry, "canWrite", cut.flag(item.get("canWrite")))
        kept.append(entry)
    out: dict[str, Any] = {"folders": kept}
    _put(out, "total", cut.integer(result.get("total")))
    _put(out, "truncated", cut.flag(result.get("truncated")))
    return out


def _file_entry(item: Mapping[str, Any], cut: _Cut) -> dict[str, Any] | None:
    document_id = cut.guid(item.get("documentId"))
    if document_id is None:
        return None
    entry: dict[str, Any] = {"documentId": document_id}
    _put(entry, "fileName", cut.text(item.get("fileName"), MAX_STRING_CHARS))
    _put(entry, "folderId", cut.guid(item.get("folderId")))
    _put(entry, "folderName", cut.text(item.get("folderName"), MAX_STRING_CHARS))
    _put(entry, "status", cut.text(item.get("status"), MAX_STRING_CHARS))
    return entry


def _search_files(result: Mapping[str, Any], cut: _Cut) -> dict[str, Any]:
    files = cut.items(result.get("files"), MAX_FILES)
    if files is None:
        raise ToolResultError("files is not a list")
    kept = [
        entry
        for item in files
        if isinstance(item, dict) and (entry := _file_entry(item, cut)) is not None
    ]
    out: dict[str, Any] = {"files": kept}
    _put(out, "total", cut.integer(result.get("total")))
    _put(out, "truncated", cut.flag(result.get("truncated")))
    return out


def _get_document_info(result: Mapping[str, Any], cut: _Cut) -> dict[str, Any]:
    found = cut.flag(result.get("found"))
    if found is None:
        raise ToolResultError("found is not a boolean")
    out: dict[str, Any] = {"found": found}
    if not found:
        return out
    entry = _file_entry(result, cut) or {}
    out.update(entry)
    _put(out, "sizeBytes", cut.integer(result.get("sizeBytes")))
    _put(out, "chunkCount", cut.integer(result.get("chunkCount")))
    _put(out, "uploadedAt", cut.text(result.get("uploadedAt"), MAX_STRING_CHARS))
    return out


def _summarize_document(result: Mapping[str, Any], cut: _Cut) -> dict[str, Any]:
    found = cut.flag(result.get("found"))
    if found is None:
        raise ToolResultError("found is not a boolean")
    out: dict[str, Any] = {"found": found}
    if not found:
        return out
    _put(out, "ready", cut.flag(result.get("ready")))
    _put(out, "documentId", cut.guid(result.get("documentId")))
    _put(out, "fileName", cut.text(result.get("fileName"), MAX_STRING_CHARS))
    _put(out, "folderId", cut.guid(result.get("folderId")))
    return out


def _counts(value: object, keys: tuple[str, ...], cut: _Cut) -> dict[str, int]:
    source = value if isinstance(value, dict) else {}
    return {key: n for key in keys if (n := cut.integer(source.get(key))) is not None}


def _get_audit_stats(result: Mapping[str, Any], cut: _Cut) -> dict[str, Any]:
    turns = result.get("turns")
    if not isinstance(turns, dict):
        raise ToolResultError("turns is not an object")
    out: dict[str, Any] = {}
    _put(out, "from", cut.text(result.get("from"), MAX_STRING_CHARS))
    _put(out, "to", cut.text(result.get("to"), MAX_STRING_CHARS))
    out["turns"] = _counts(
        turns, ("answered", "refused", "noRelevantChunks", "failed", "blocked"), cut
    )
    for key in ("tokensIn", "tokensOut", "avgLatencyMs"):
        _put(out, key, cut.integer(result.get(key)))
    flags = cut.items(result.get("topFlags"), MAX_TOP_FLAGS) or []
    out["topFlags"] = [
        {"flag": flag, "count": count}
        for item in flags
        if isinstance(item, dict)
        and (flag := cut.text(item.get("flag"), MAX_STRING_CHARS))
        and (count := cut.integer(item.get("count"))) is not None
    ]
    calls = result.get("toolCalls")
    if isinstance(calls, dict):
        by_tool = calls.get("byTool")
        names = list(by_tool)[:MAX_BY_TOOL] if isinstance(by_tool, dict) else []
        if isinstance(by_tool, dict) and len(by_tool) > MAX_BY_TOOL:
            cut.truncated = True
        out["toolCalls"] = {
            **_counts(calls, ("total",), cut),
            "byTool": {
                label: n
                for name in names
                if (label := cut.text(name, MAX_STRING_CHARS))
                and (n := cut.integer(by_tool.get(name) if isinstance(by_tool, dict) else None))
                is not None
            },
        }
    out["logins"] = _counts(result.get("logins"), ("succeeded", "failed"), cut)
    return out


_PROJECTIONS = {
    "list_my_folders": _list_my_folders,
    "search_files": _search_files,
    "get_document_info": _get_document_info,
    "summarize_document": _summarize_document,
    "get_audit_stats": _get_audit_stats,
}
_LISTS = ("folders", "files", "topFlags")


def _dump(data: Mapping[str, Any]) -> str:
    return json.dumps(data, ensure_ascii=False, separators=(",", ":"))


def format_result(name: str, result: object) -> FormattedResult:
    """The result of tool `name` as safe prompt text, or `ToolResultError` when it is not the shape
    the contract promises. Only the fields of the contract are kept; strings are cleaned and cut;
    lists are cut to their caps; the whole is at most `MAX_RESULT_CHARS` (the longest list loses
    items until it fits)."""
    projection = _PROJECTIONS.get(name)
    if projection is None or not isinstance(result, dict):
        raise ToolResultError("not a result of a known tool")
    cut = _Cut()
    data = projection(result, cut)
    text = _dump(data)
    while len(text) > MAX_RESULT_CHARS:
        longest = max(
            (key for key in _LISTS if data.get(key)), key=lambda key: len(data[key]), default=None
        )
        if longest is None:
            raise ToolResultError("the result is too large")
        data[longest].pop()
        cut.truncated = True
        text = _dump(data)
    return FormattedResult(text, cut.truncated, data)
