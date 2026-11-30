"""Ollama (MIT) as the local fallback and offline model, over its HTTP API (spec 3).

`POST /api/chat` with `"stream": true` answers with newline-delimited JSON: every line carries a
piece of `message.content`; the last one has `"done": true` plus `prompt_eval_count` and
`eval_count` (token counts) and a `done_reason`. A failure before the first byte is an HTTP status
with a JSON `{"error": "..."}` body; a failure after streaming began is a final line with an
`error` property while the status stays 200 (docs.ollama.com/api/errors). Both become the typed
errors of `base.py`; the server's message is never passed on (it can echo the prompt).

One local model serves every task. A request with a `response_schema` sends it as the `format`
field (structured output). `num_ctx` is always sent: without it Ollama silently drops the *oldest*
tokens of an over-long prompt, which is the system prompt.
"""

import json
import logging
from collections.abc import AsyncGenerator
from typing import Any

import httpx

from app.adapters.llm.base import (
    LlmCompletion,
    LlmEvent,
    LlmRateLimitedError,
    LlmRequest,
    LlmTask,
    LlmTimeoutError,
    LlmUnavailableError,
    TextDelta,
    Usage,
    collect,
)

logger = logging.getLogger(__name__)

CONNECT_TIMEOUT_SECONDS = 5.0


class OllamaClient:
    def __init__(
        self,
        *,
        base_url: str,
        model: str,
        timeout_seconds: float = 120.0,
        num_ctx: int = 8192,
        client: httpx.AsyncClient | None = None,
    ) -> None:
        self._model = model
        self._num_ctx = num_ctx
        self._client = client or httpx.AsyncClient(
            base_url=base_url,
            timeout=httpx.Timeout(
                timeout_seconds, connect=CONNECT_TIMEOUT_SECONDS
            ),  # the read timeout is the gap between two lines, not the whole answer
            trust_env=False,  # a local container: never via a proxy from the environment (R30)
        )

    def model_for(self, task: LlmTask) -> str:
        return self._model

    async def aclose(self) -> None:
        await self._client.aclose()

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self._model, self.stream(request))

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        payload = self._payload(request)
        try:
            async with self._client.stream("POST", "/api/chat", json=payload) as response:
                if response.status_code != 200:
                    raise _error_for_status(response.status_code)
                async for line in response.aiter_lines():
                    for event in _parse_line(line):
                        yield event
        except httpx.TimeoutException as exc:
            raise LlmTimeoutError() from exc
        except httpx.HTTPError as exc:
            logger.warning("Ollama request failed: %s", type(exc).__name__)
            raise LlmUnavailableError() from exc

    def _payload(self, request: LlmRequest) -> dict[str, Any]:
        messages: list[dict[str, str]] = []
        if request.system:
            messages.append({"role": "system", "content": request.system})
        messages.extend({"role": m.role, "content": m.content} for m in request.messages)
        payload: dict[str, Any] = {
            "model": self._model,
            "messages": messages,
            "stream": True,
            "options": {
                "temperature": request.temperature,
                "num_predict": request.max_output_tokens,
                "num_ctx": self._num_ctx,
            },
        }
        if request.response_schema is not None:
            payload["format"] = request.response_schema  # Ollama's structured output: a JSON schema
        return payload


def _error_for_status(status: int) -> Exception:
    if status == 429:
        return LlmRateLimitedError()
    if status in (408, 504):
        return LlmTimeoutError()
    if status >= 500:
        return LlmUnavailableError()
    # 400, 401, 403, 404 (model not pulled): another attempt would fail the same way.
    return LlmUnavailableError(retryable=False)


def _parse_line(line: str) -> list[LlmEvent]:
    """The events of one NDJSON line (the last line may carry text and the usage together)."""
    if not line.strip():
        return []
    try:
        data = json.loads(line)
    except ValueError as exc:
        raise LlmUnavailableError() from exc
    if not isinstance(data, dict) or "error" in data:
        raise LlmUnavailableError()

    events: list[LlmEvent] = []
    message = data.get("message")
    content = message.get("content") if isinstance(message, dict) else None
    if isinstance(content, str) and content:
        events.append(TextDelta(content))
    if data.get("done") is True:
        events.append(
            Usage(
                tokens_in=_count(data.get("prompt_eval_count")),
                tokens_out=_count(data.get("eval_count")),
                truncated=data.get("done_reason") == "length",
            )
        )
    return events


def _count(value: object) -> int | None:
    return value if isinstance(value, int) and not isinstance(value, bool) and value >= 0 else None
