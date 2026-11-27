"""The tool port (spec 4.3, 5.2): what `core/` and `services/` may know about calling a tool.

A tool call goes to the .NET API (`POST /internal/tools/{name}`), which authorises it again on every
call and answers with a small result. The port hides how: the HTTP adapter (`http_executor.py`)
implements it, and the tests use a fake. An executor never raises for something .NET can answer; it
returns a `ToolOutcome` with one of the statuses below. It never logs or returns the context token
or the internal key.
"""

from collections.abc import Mapping
from dataclasses import dataclass
from typing import Any, Literal, Protocol

# What .NET (or the network) answered, in one word:
#   ok            200 {"status": "ok", "result": {...}}
#   unauthorized  401 (key or context token missing, wrong, expired; user gone; chat not theirs)
#   denied        403 tool_not_allowed (unknown tool, or one the user's current role does not have)
#   invalid       422 invalid_arguments
#   rate_limited  429 tool_call_limit (more calls than one token may make)
#   timeout       504 tool_timeout, or no answer in time
#   error         anything else (5xx, a body that is not the contract, the network)
ToolStatus = Literal["ok", "unauthorized", "denied", "invalid", "rate_limited", "timeout", "error"]


@dataclass(frozen=True, slots=True)
class ToolOutcome:
    status: ToolStatus
    result: dict[str, Any] | None = (
        None  # only for `ok`; untrusted until `core/tools.format_result`
    )


class ToolExecutor(Protocol):
    async def execute(
        self,
        *,
        name: str,
        arguments: Mapping[str, str],
        context_token: str,
        correlation_id: str,
    ) -> ToolOutcome:
        """Runs the tool `name` with `arguments` for the user and chat the `context_token` names.
        `correlation_id` may be empty (no header is sent)."""
        ...
