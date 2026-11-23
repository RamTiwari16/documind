"""The fallback chain of spec component 17: Gemini, retried with backoff, then Ollama.

Rules, all about *when* a failure may be retried:

* Before the first token a retryable failure (429, timeout, 5xx, transport) is retried with an
  exponentially growing delay, at most `max_retries` times. After the last attempt, or at once for
  a failure that is not retryable (a rejected key, an unknown model), the local fallback gets one
  attempt and its answer is marked `fallback_used`.
* After the first token nothing is retried or switched: the consumer has already seen text, so a
  second model would splice a different answer into the first. The error is raised as it is.
* A safety block is an answer, not an outage: it is never retried and never sent to the fallback.
* The small-model tasks (`SMALL_MODEL_TASKS`: the follow-up rewrite, the intent classifier and the
  history summary) are optional work: one attempt on the primary model with a short timeout, no
  retries here, no fallback. A transient failure is retried once by the caller, inside the
  caller's own deadline (`core/structured.py`); if one fails the caller goes on without it (the
  user's own words, the default intent, the old summary).
* If every provider failed, the error is `LlmTimeoutError` when all of them timed out, otherwise
  `LlmUnavailableError`; nothing from a provider's message is passed on.

The sleep function is injected, so tests do not wait.
"""

import asyncio
import contextlib
import logging
from collections.abc import AsyncGenerator, Awaitable, Callable
from dataclasses import dataclass

from app.adapters.llm.base import (
    SMALL_MODEL_TASKS,
    LlmClient,
    LlmCompletion,
    LlmError,
    LlmEvent,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTask,
    LlmTimeoutError,
    LlmUnavailableError,
    StreamStart,
    TextDelta,
    Usage,
    collect,
)

logger = logging.getLogger(__name__)

Sleep = Callable[[float], Awaitable[None]]


@dataclass(frozen=True, slots=True)
class _Provider:
    client: LlmClient
    is_fallback: bool
    attempts: int
    timeout_seconds: float


class ResilientLlmClient:
    def __init__(
        self,
        primary: LlmClient | None,
        fallback: LlmClient | None,
        *,
        max_retries: int = 2,
        backoff_base_seconds: float = 1.0,
        backoff_cap_seconds: float = 8.0,
        primary_timeout_seconds: float = 30.0,
        fallback_timeout_seconds: float = 120.0,
        rewrite_timeout_seconds: float = 10.0,
        sleep: Sleep = asyncio.sleep,
    ) -> None:
        self._rewrite_provider = (
            _Provider(primary, False, 1, rewrite_timeout_seconds) if primary else None
        )
        self._providers = [
            *(
                [_Provider(primary, False, 1 + max(0, max_retries), primary_timeout_seconds)]
                if primary
                else []
            ),
            *([_Provider(fallback, True, 1, fallback_timeout_seconds)] if fallback else []),
        ]
        self._backoff_base = backoff_base_seconds
        self._backoff_cap = backoff_cap_seconds
        self._sleep = sleep

    def model_for(self, task: LlmTask) -> str:
        """The model that is tried first (what the caller reports if nothing answers)."""
        return self._providers[0].client.model_for(task) if self._providers else "none"

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self.model_for(request.task), self.stream(request))

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        errors: list[LlmError] = []
        # Rewrite, intent and history summary are optional: one quick attempt on the primary model,
        # no retries and no local fallback, so each costs the turn only `rewrite_timeout_seconds`.
        providers = (
            [self._rewrite_provider]
            if request.task in SMALL_MODEL_TASKS and self._rewrite_provider
            else self._providers
        )
        for provider in providers:
            for attempt in range(provider.attempts):
                started = False
                try:
                    async with contextlib.aclosing(self._attempt(provider, request)) as events:
                        async for event in events:
                            started = started or isinstance(event, TextDelta)
                            yield event
                except LlmSafetyBlockedError:
                    raise
                except LlmError as error:
                    if started:
                        raise
                    errors.append(error)
                    if error.retryable and attempt + 1 < provider.attempts:
                        await self._sleep(self._delay(attempt))
                        continue
                    break
                else:
                    return
        raise _summary(errors)

    def _delay(self, attempt: int) -> float:
        return float(min(self._backoff_cap, self._backoff_base * (2.0**attempt)))

    async def _attempt(
        self, provider: _Provider, request: LlmRequest
    ) -> AsyncGenerator[LlmEvent, None]:
        """One call of one provider: `StreamStart`, the text, then the usage."""
        model = provider.client.model_for(request.task)
        usage: Usage | None = None
        started = False
        async with contextlib.aclosing(provider.client.stream(request)) as events:
            while True:
                try:
                    event = await asyncio.wait_for(anext(events), provider.timeout_seconds)
                except StopAsyncIteration:
                    break
                except TimeoutError as exc:
                    raise LlmTimeoutError() from exc
                except LlmError:
                    raise
                except Exception as exc:
                    # A provider is supposed to raise LlmError only; a bug in an adapter must
                    # cost one provider, not the turn. Only the type is logged (no text).
                    logger.warning("LLM provider failed unexpectedly: %s", type(exc).__name__)
                    raise LlmUnavailableError(retryable=False) from exc
                if isinstance(event, TextDelta):
                    if not event.text:
                        continue
                    if not started:
                        started = True
                        yield StreamStart(model, provider.is_fallback)
                    yield event
                elif isinstance(event, Usage):
                    usage = event
        if not started:
            yield StreamStart(model, provider.is_fallback)
        if usage is not None:
            yield usage


def _summary(errors: list[LlmError]) -> LlmError:
    if not errors:
        return LlmUnavailableError("No LLM provider is configured.", retryable=False)
    if all(isinstance(error, LlmTimeoutError) for error in errors):
        return LlmTimeoutError()
    if len(errors) == 1:
        return errors[0]
    return LlmUnavailableError()
