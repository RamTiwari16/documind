"""The tool executor over HTTP (httpx, BSD-3): `POST {base}/internal/tools/{name}` on the .NET API.

What is on the wire, and where it comes from:

* The URL path is one of five fixed strings picked from `TOOL_PATHS` by the tool NAME. A name that
  is not in the table makes no request at all, so nothing the model wrote can become a path, a query
  string or another host. Arguments go only in the JSON body, `{"arguments": {...}}`.
* Headers: `X-Internal-Api-Key` (the shared secret), `X-Context-Token` (issued by .NET for this user
  and chat, only forwarded here) and `X-Correlation-Id` (only when it is plainly safe).
* Redirects are never followed (the key must not travel to another host), the answer is read with a
  size limit, and the time limit is at most 10 seconds (the spec's limit per call).
* Neither the key nor the token is ever logged, put in an exception or returned. A failure is logged
  as the tool name and a status only.

Statuses (docs/plan/M6.md): 200 with `{"status": "ok", "result": {...}}` is `ok`; 401
`unauthorized`; 403 `denied`; 422 `invalid`; 429 `rate_limited`; 504 and a client-side timeout
`timeout`; everything else, including a 200 that is not the contract, is `error`."""

import json
import logging
import re
from collections.abc import Mapping
from typing import Any, Final

import httpx

from app.adapters.tools.base import ToolOutcome, ToolStatus
from app.core.tools import TOOL_NAMES

logger = logging.getLogger(__name__)

# One fixed path per tool name, derived from the one table of tool names (`core/tools.py`).
TOOL_PATHS: Final[Mapping[str, str]] = {name: f"/internal/tools/{name}" for name in TOOL_NAMES}
MAX_TIMEOUT_SECONDS: Final = 10.0
MAX_RESPONSE_BYTES: Final = 64 * 1024  # a result is capped by .NET and again by `core/tools`
KEY_HEADER: Final = "X-Internal-Api-Key"
TOKEN_HEADER: Final = "X-Context-Token"  # noqa: S105 (the name of a header, not a secret)
CORRELATION_HEADER: Final = "X-Correlation-Id"
# .NET keeps exactly this form of correlation id and replaces anything else with a fresh one.
_SAFE_CORRELATION_ID = re.compile(r"[A-Za-z0-9._-]{1,64}")

_ERROR_STATUS: Final[Mapping[int, ToolStatus]] = {
    401: "unauthorized",
    403: "denied",
    422: "invalid",
    429: "rate_limited",
    504: "timeout",
}


class HttpToolExecutor:
    def __init__(
        self,
        *,
        base_url: str,
        internal_api_key: str,
        timeout_seconds: float = MAX_TIMEOUT_SECONDS,
        client: httpx.AsyncClient | None = None,
    ) -> None:
        if not base_url.startswith(("http://", "https://")):
            raise ValueError("the tools base URL must start with http:// or https://")
        self.base_url = base_url.rstrip("/")
        self.timeout_seconds = min(float(timeout_seconds), MAX_TIMEOUT_SECONDS)
        self._key = internal_api_key
        self._owns_client = client is None
        self._client = client or httpx.AsyncClient(
            timeout=httpx.Timeout(self.timeout_seconds),
            follow_redirects=False,
            # The internal key and the context token go to the API: never through a proxy that an
            # HTTP(S)_PROXY variable (set for the Gemini egress) would put in the way (R30).
            trust_env=False,
        )

    def __repr__(self) -> str:
        return f"HttpToolExecutor(base_url={self.base_url!r})"

    async def aclose(self) -> None:
        if self._owns_client:
            await self._client.aclose()

    async def execute(
        self,
        *,
        name: str,
        arguments: Mapping[str, str],
        context_token: str,
        correlation_id: str,
    ) -> ToolOutcome:
        path = TOOL_PATHS.get(name)
        if path is None:
            logger.warning("tool call refused: not one of the known tools")
            return ToolOutcome("error")
        headers = {KEY_HEADER: self._key, TOKEN_HEADER: context_token}
        if _SAFE_CORRELATION_ID.fullmatch(correlation_id):
            headers[CORRELATION_HEADER] = correlation_id
        try:
            return await self._post(name, path, dict(arguments), headers)
        except httpx.TimeoutException:
            logger.warning("tool call %s: timeout", name)
            return ToolOutcome("timeout")
        except (httpx.HTTPError, ValueError, UnicodeError) as exc:
            # Only the type: the text of a transport error can quote a header (the token).
            logger.warning("tool call %s failed: %s", name, type(exc).__name__)
            return ToolOutcome("error")

    async def _post(
        self, name: str, path: str, arguments: dict[str, str], headers: dict[str, str]
    ) -> ToolOutcome:
        async with self._client.stream(
            "POST",
            self.base_url + path,
            json={"arguments": arguments},
            headers=headers,
            timeout=self.timeout_seconds,
        ) as response:
            status = _ERROR_STATUS.get(response.status_code)
            if status is not None:
                logger.info("tool call %s: HTTP %d", name, response.status_code)
                return ToolOutcome(status)
            if response.status_code != 200:
                logger.warning("tool call %s: HTTP %d", name, response.status_code)
                return ToolOutcome("error")
            body = bytearray()
            async for piece in response.aiter_bytes():
                body.extend(piece)
                if len(body) > MAX_RESPONSE_BYTES:
                    logger.warning("tool call %s: the answer is too large", name)
                    return ToolOutcome("error")
        return _parse_ok(name, bytes(body))


def _parse_ok(name: str, body: bytes) -> ToolOutcome:
    try:
        data: Any = json.loads(body)
    except ValueError:
        logger.warning("tool call %s: the answer is not JSON", name)
        return ToolOutcome("error")
    result = data.get("result") if isinstance(data, dict) else None
    if not isinstance(data, dict) or data.get("status") != "ok" or not isinstance(result, dict):
        logger.warning("tool call %s: the answer is not the contract", name)
        return ToolOutcome("error")
    return ToolOutcome("ok", result)
