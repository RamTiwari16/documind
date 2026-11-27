"""The fallback chain of spec component 17: Gemini, retried with backoff, then Ollama.

Rules, all about *when* a failure may be retried:

* Before the first token a retryable failure (429, timeout, 5xx, transport) is retried with an
  exponentially growing delay, at most `max_retries` times. After the last attempt, or at once for
  a failure that is not retryable (a rejected key, an unknown model), the local fallback gets one
  attempt and its answer is marked `fallback_used`.
* After the first token nothing is retried or switched: the consumer has already seen text, so a
  second model would splice a different answer into the first. The error is raised as it is.
* A safety block is an answer, not an outage: it is never retried and never sent to the fallback.
* The optional tasks (`OPTIONAL_TASKS`: the follow-up rewrite, the intent classifier, the history
  summary and the tool choice) are optional work: one attempt on the primary model with a short
  timeout, no retries here, no fallback. A transient failure is retried once by the caller, inside
  the caller's own deadline (`core/structured.py`); if one fails the caller goes on without it (the
  user's own words, the default intent, the old summary, the M5 path).
* If every provider failed, the error is `LlmTimeoutError` when all of them timed out, otherwise
  `LlmUnavailableError`; nothing from a provider's message is passed on.
* A circuit breaker per (provider, model name) (M6, ADR-020; the free Gemini quota is per model).
  `breaker_failures` consecutive retryable failures open it for `breaker_cooldown_seconds`. While it
  is open the provider is skipped at once: no call and no sleep, so a dead model costs nothing
  instead of every question waiting out its timeouts. After the cooldown exactly ONE trial call is
  let through (a concurrent call is skipped): its success closes the breaker, its failure opens it
  again for another cooldown. A safety block is an answer (the provider is up): it never counts as
  a failure and it ends a run of failures. A failure that is not retryable (a rejected key, an
  unknown model) does not count either, but a failed trial opens the breaker again whatever the kind
  of failure. A call that carries the caller's deadline (`LlmRequest.deadline_at`, set by the
  small-model steps) is ended here a little before it with `LlmTimeoutError`, so a model that only
  hangs opens the breaker instead of being cancelled unseen by the caller; a cancellation after that
  point is counted too, an earlier one (the client left) is not. The state is per process: a
  restart closes every breaker. Opening and closing are logged with the provider and the model
  name only.

The sleep function and the clock are injected, so tests do not wait.
"""

import asyncio
import contextlib
import logging
import time
from collections.abc import AsyncGenerator, Awaitable, Callable
from dataclasses import dataclass

from app.adapters.llm.base import (
    OPTIONAL_TASKS,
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
Clock = Callable[[], float]

DEFAULT_BREAKER_FAILURES = 5
DEFAULT_BREAKER_COOLDOWN_SECONDS = 60.0
# A call with a caller deadline is ended this much (at most a fifth of it) BEFORE the deadline, so
# the provider timeout is what the breaker sees and the caller never has to cancel it. (Two timers
# that fall due in the same event-loop tick cancel the task once and the OUTER one wins: the margin
# must be well above the clock granularity, about 16 ms on Windows. If it still happens, the
# cancellation after our own deadline is counted in `stream`.)
DEADLINE_MARGIN_SECONDS = 0.1
# The event loop fires a timer up to one clock tick early (what its own `_clock_resolution` is).
_CLOCK_TICK_SECONDS = time.get_clock_info("monotonic").resolution


@dataclass(frozen=True, slots=True)
class _Provider:
    client: LlmClient
    is_fallback: bool
    attempts: int
    timeout_seconds: float

    @property
    def name(self) -> str:
        """`GeminiClient` -> `gemini`: what the log says about the provider (never a prompt)."""
        return type(self.client).__name__.removesuffix("Client").lower()


class _CircuitOpenError(LlmUnavailableError):
    """The provider was skipped because its breaker is open. Not retryable: a caller that retries
    after a pause would only wait for nothing."""

    retryable = False


class _Breaker:
    """closed, then N consecutive retryable failures, open for a cooldown, one trial, closed or
    open."""

    def __init__(self, *, label: str, failures: int, cooldown_seconds: float, clock: Clock) -> None:
        self._label = label
        self._limit = max(1, failures)
        self._cooldown = cooldown_seconds
        self._clock = clock
        self._failures = 0
        self._opened_at: float | None = None  # None: closed
        self._trial_running = False

    @property
    def is_open(self) -> bool:
        return self._opened_at is not None

    def allow(self) -> bool:
        """True when a call may be made. After the cooldown the first caller gets the one trial."""
        if self._opened_at is None:
            return True
        if self._trial_running or self._clock() < self._opened_at + self._cooldown:
            return False
        self._trial_running = True
        return True

    def release(self) -> None:
        """The call ended without an outcome (the caller walked away): free the trial."""
        self._trial_running = False

    def succeeded(self) -> None:
        """The provider answered (a safety block counts: it is an answer)."""
        self._trial_running = False
        self._failures = 0
        if self._opened_at is not None:
            self._opened_at = None
            logger.info("LLM circuit closed: %s", self._label)

    def failed(self, error: LlmError) -> None:
        was_trial = self._trial_running
        self._trial_running = False
        if was_trial:
            self._opened_at = self._clock()  # a failed trial: another full cooldown
            self._failures = 0
            return
        if not error.retryable:
            return  # not an outage: neither counted nor forgiven
        self._failures += 1
        if self._failures >= self._limit and self._opened_at is None:
            self._opened_at = self._clock()
            self._failures = 0
            logger.warning(
                "LLM circuit opened: %s, skipped for %.0f s after %d failures in a row",
                self._label,
                self._cooldown,
                self._limit,
            )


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
        breaker_failures: int = DEFAULT_BREAKER_FAILURES,
        breaker_cooldown_seconds: float = DEFAULT_BREAKER_COOLDOWN_SECONDS,
        sleep: Sleep = asyncio.sleep,
        clock: Clock = time.monotonic,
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
        self._clock = clock
        self._breaker_failures = breaker_failures
        self._breaker_cooldown = breaker_cooldown_seconds
        self._breakers: dict[tuple[bool, str, str], _Breaker] = {}

    @property
    def breaker_settings(self) -> tuple[int, float]:
        """(consecutive failures that open a breaker, seconds it stays open)."""
        return self._breaker_failures, self._breaker_cooldown

    def model_for(self, task: LlmTask) -> str:
        """The model that is tried first (what the caller reports if nothing answers)."""
        return self._providers[0].client.model_for(task) if self._providers else "none"

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self.model_for(request.task), self.stream(request))

    def _breaker_for(self, provider: _Provider, task: LlmTask) -> _Breaker:
        """One per (primary or fallback, provider, model name): the quota is per model."""
        model = provider.client.model_for(task)
        key = (provider.is_fallback, provider.name, model)
        breaker = self._breakers.get(key)
        if breaker is None:
            breaker = _Breaker(
                label=f"provider={provider.name} model={model}",
                failures=self._breaker_failures,
                cooldown_seconds=self._breaker_cooldown,
                clock=self._clock,
            )
            self._breakers[key] = breaker
        return breaker

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        errors: list[LlmError] = []
        loop = asyncio.get_running_loop()
        deadline_at: float | None = None  # when the CALLER gives up, less the margin
        if request.deadline_at is not None:
            left = max(0.0, request.deadline_at - loop.time())
            deadline_at = request.deadline_at - min(DEADLINE_MARGIN_SECONDS, left / 5)
        # Rewrite, intent, history summary and tool choice are optional: one quick attempt on the
        # primary model, no retries and no local fallback, so each costs the turn only
        # `rewrite_timeout_seconds`.
        providers = (
            [self._rewrite_provider]
            if request.task in OPTIONAL_TASKS and self._rewrite_provider
            else self._providers
        )
        for provider in providers:
            breaker = self._breaker_for(provider, request.task)
            for attempt in range(provider.attempts):
                if not breaker.allow():
                    errors.append(_CircuitOpenError("circuit open"))
                    break  # skipped at once: no call and no sleep
                started = False
                try:
                    async with contextlib.aclosing(
                        self._attempt(provider, request, deadline_at)
                    ) as events:
                        async for event in events:
                            started = started or isinstance(event, TextDelta)
                            yield event
                except LlmSafetyBlockedError:
                    breaker.succeeded()  # an answer, not an outage
                    raise
                except asyncio.CancelledError:
                    # Cancelled after the caller's deadline (less the margin) has passed: the
                    # caller's clock ended a call that only hung, which is a timeout. Cancelled
                    # earlier: the client left, not the provider's fault, nothing is counted.
                    if deadline_at is not None and loop.time() + _CLOCK_TICK_SECONDS >= deadline_at:
                        breaker.failed(LlmTimeoutError())
                    raise
                except LlmError as error:
                    breaker.failed(error)
                    if started:
                        raise
                    errors.append(error)
                    if breaker.is_open:
                        break  # no backoff for an attempt that will not be made
                    if error.retryable and attempt + 1 < provider.attempts:
                        await self._sleep(self._delay(attempt))
                        continue
                    break
                else:
                    breaker.succeeded()
                    return
                finally:
                    breaker.release()  # a no-op unless the caller walked away during a trial
        raise _summary(errors)

    def _delay(self, attempt: int) -> float:
        return float(min(self._backoff_cap, self._backoff_base * (2.0**attempt)))

    async def _attempt(
        self, provider: _Provider, request: LlmRequest, deadline_at: float | None
    ) -> AsyncGenerator[LlmEvent, None]:
        """One call of one provider: `StreamStart`, the text, then the usage."""
        model = provider.client.model_for(request.task)
        usage: Usage | None = None
        started = False
        loop = asyncio.get_running_loop()
        async with contextlib.aclosing(provider.client.stream(request)) as events:
            while True:
                limit = provider.timeout_seconds
                if deadline_at is not None:
                    limit = max(0.0, min(limit, deadline_at - loop.time()))
                try:
                    event = await asyncio.wait_for(anext(events), limit)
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
    skipped = [error for error in errors if isinstance(error, _CircuitOpenError)]
    if len(skipped) == len(errors):
        return skipped[0]  # every provider is skipped: an immediate, non-retryable error
    errors = [error for error in errors if not isinstance(error, _CircuitOpenError)]
    if all(isinstance(error, LlmTimeoutError) for error in errors):
        return LlmTimeoutError()
    if len(errors) == 1:
        return errors[0]
    return LlmUnavailableError()
