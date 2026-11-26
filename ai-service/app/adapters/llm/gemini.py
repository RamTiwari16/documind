"""Gemini through the official `google-genai` SDK (Apache-2.0), the only file that imports it.

Calls used (checked against the installed 3.3.0 sources and https://googleapis.github.io/python-genai/):

* `genai.Client(api_key=..., http_options=types.HttpOptions(timeout=<milliseconds>,
  retry_options=types.HttpRetryOptions(attempts=1)))`: one attempt, because retrying is the job
  of `ResilientLlmClient` (the SDK's own retry would multiply the waits and hide the 429s).
* `await client.aio.models.generate_content_stream(model=, contents=, config=)` returns an async
  iterator of `GenerateContentResponse`; `chunk.text` joins the text parts of the first candidate
  (thought parts are skipped), `chunk.usage_metadata.prompt_token_count / candidates_token_count /
  thoughts_token_count` count tokens, and `chunk.candidates[0].finish_reason` says why it stopped.
* A request with a `response_schema` sets `response_mime_type="application/json"` and
  `response_json_schema=<schema>` on the config (structured output, spec component 12).
* A blocked *prompt* shows as `chunk.prompt_feedback.block_reason`; a blocked *answer* as a
  `finish_reason` of SAFETY, BLOCKLIST, PROHIBITED_CONTENT, SPII and the like. Both become
  `LlmSafetyBlockedError` (a polite refusal, spec 17). RECITATION (the reply quotes a source at
  length) is not a refusal: it ends the answer early, so it is reported as truncated.
* Failures raise `google.genai.errors.APIError` with `.code` (the HTTP status); the message is
  never logged or passed on because it may quote the request.

The model names come from the settings; this file has no default. Which of the two serves a task is
the routing table's answer (M6), not a constant set in this file.
"""

import logging
from collections.abc import AsyncGenerator
from typing import Any

from google import genai
from google.genai import errors, types

from app.adapters.llm.base import (
    LlmCompletion,
    LlmError,
    LlmEvent,
    LlmRateLimitedError,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTask,
    LlmTimeoutError,
    LlmUnavailableError,
    TextDelta,
    Usage,
    collect,
)
from app.core.routing import RoutingTable

logger = logging.getLogger(__name__)

_BLOCKING_FINISH_REASONS = frozenset(
    {
        types.FinishReason.SAFETY,
        types.FinishReason.BLOCKLIST,
        types.FinishReason.PROHIBITED_CONTENT,
        types.FinishReason.SPII,
        types.FinishReason.MODEL_ARMOR,
        types.FinishReason.IMAGE_SAFETY,
        types.FinishReason.IMAGE_PROHIBITED_CONTENT,
    }
)


class GeminiClient:
    def __init__(
        self,
        *,
        api_key: str,
        model_main: str,
        model_small: str,
        timeout_seconds: float = 30.0,
        thinking_budget: int | None = None,
        routes: RoutingTable | None = None,
        client: Any = None,
    ) -> None:
        self._model_main = model_main
        self._model_small = model_small
        self._routes = routes or RoutingTable.default()
        self._thinking_budget = thinking_budget
        self._client: Any = client or genai.Client(
            api_key=api_key,
            http_options=types.HttpOptions(
                timeout=int(timeout_seconds * 1000),
                retry_options=types.HttpRetryOptions(attempts=1),
            ),
        )

    def model_for(self, task: LlmTask) -> str:
        """The model of the task's tier in the routing table (`core/routing.py`)."""
        return self._model_small if self._routes.tier_for(task) == "small" else self._model_main

    async def aclose(self) -> None:
        await self._client.aio.aclose()

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self.model_for(request.task), self.stream(request))

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        truncated = False
        tokens_in: int | None = None
        tokens_out: int | None = None
        try:
            chunks = await self._client.aio.models.generate_content_stream(
                model=self.model_for(request.task),
                contents=_contents(request),
                config=self._config(request),
            )
            try:
                async for chunk in chunks:
                    _raise_if_blocked(chunk)
                    if text := chunk.text:
                        yield TextDelta(text)
                    reported = _usage_of(chunk)
                    if reported is not None:
                        tokens_in, tokens_out = reported
                    truncated = truncated or _hit_the_limit(chunk)
            finally:
                close = getattr(chunks, "aclose", None)
                if close is not None:
                    await close()
        except LlmError:
            raise
        except errors.APIError as exc:
            raise _error_for(exc) from exc
        except Exception as exc:
            logger.warning("Gemini request failed: %s", type(exc).__name__)
            raise _error_for_transport(exc) from exc
        yield Usage(tokens_in, tokens_out, truncated)

    def _config(self, request: LlmRequest) -> types.GenerateContentConfig:
        structured = request.response_schema is not None
        return types.GenerateContentConfig(
            system_instruction=request.system or None,
            max_output_tokens=request.max_output_tokens,
            temperature=request.temperature,
            thinking_config=(
                types.ThinkingConfig(thinking_budget=self._thinking_budget)
                if self._thinking_budget is not None
                else None
            ),
            # Structured output: both fields or neither. `response_json_schema` takes a plain JSON
            # schema; the older `response_schema` field (SDK types) is not used.
            response_mime_type="application/json" if structured else None,
            response_json_schema=request.response_schema,
        )


def _contents(request: LlmRequest) -> list[types.Content]:
    # Gemini calls the assistant "model".
    return [
        types.Content(
            role="user" if message.role == "user" else "model",
            parts=[types.Part(text=message.content)],
        )
        for message in request.messages
    ]


def _raise_if_blocked(chunk: types.GenerateContentResponse) -> None:
    feedback = chunk.prompt_feedback
    if (
        feedback is not None
        and feedback.block_reason is not None
        and feedback.block_reason != types.BlockedReason.BLOCKED_REASON_UNSPECIFIED
    ):
        raise LlmSafetyBlockedError()
    if chunk.candidates and chunk.candidates[0].finish_reason in _BLOCKING_FINISH_REASONS:
        raise LlmSafetyBlockedError()


def _hit_the_limit(chunk: types.GenerateContentResponse) -> bool:
    """The answer stopped before its end. RECITATION counts: Gemini stops a reply that quotes a
    source at length, and quoting documents is what this service is for, so what was already
    streamed is a cut-short answer (flag `answer_truncated`), not a refusal."""
    return bool(
        chunk.candidates
        and chunk.candidates[0].finish_reason
        in (types.FinishReason.MAX_TOKENS, types.FinishReason.RECITATION)
    )


def _usage_of(chunk: types.GenerateContentResponse) -> tuple[int | None, int | None] | None:
    metadata = chunk.usage_metadata
    if metadata is None:
        return None
    answered = metadata.candidates_token_count
    thought = metadata.thoughts_token_count
    tokens_out = None if answered is None and thought is None else (answered or 0) + (thought or 0)
    return metadata.prompt_token_count, tokens_out


def _error_for(error: errors.APIError) -> LlmError:
    code = error.code
    if code == 429:
        return LlmRateLimitedError()
    if code in (408, 504):
        return LlmTimeoutError()
    if isinstance(code, int) and code >= 500:
        return LlmUnavailableError()
    # 400, 401, 403, 404 (a rejected key, a model that does not exist): retrying cannot help.
    return LlmUnavailableError(retryable=False)


def _error_for_transport(error: Exception) -> LlmError:
    """The SDK lets httpx/httpx2/asyncio errors through; a timeout is told apart by its class."""
    names = {cls.__name__ for cls in type(error).__mro__}
    if any("Timeout" in name for name in names):
        return LlmTimeoutError()
    return LlmUnavailableError()
