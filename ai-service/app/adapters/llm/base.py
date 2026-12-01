"""The LLM port (spec 4.3): what `core/` and `services/` may know about a language model.

Every provider (Gemini, Ollama, the fake) turns its own wire format and its own errors into the
types below, so nothing above `adapters/llm` imports an SDK. A request names the *task*
("answer", "rewrite", ...), not a model: model names come from configuration inside each adapter
(spec 3: never hard-coded). Which model serves which task is the routing table of `core/routing.py`
(M6, spec component 18); the four internal tasks (`OPTIONAL_TASKS`) are optional work whatever the
table says.

A stream is a sequence of `TextDelta` items, then at most one `Usage`. The resilient wrapper adds
a `StreamStart` before the first text, so the caller learns which model answered and whether the
local fallback was used. Providers fail with the typed errors below; nothing else escapes.
"""

from collections.abc import AsyncGenerator
from dataclasses import dataclass
from typing import Any, Final, Literal, Protocol

LlmTask = Literal["answer", "summarize", "rewrite", "intent", "history_summary", "tool_choice"]
LlmRole = Literal["user", "assistant"]

# Internal steps nobody reads: they are optional work (one quick attempt on the primary provider, no
# retries, no local fallback: if one fails the turn goes on without it). This is a fixed property of
# the task, NOT a routing choice: a typo in `LLM_ROUTES` must not turn the answer into best-effort
# work.
OPTIONAL_TASKS: Final[frozenset[LlmTask]] = frozenset(
    {"rewrite", "intent", "history_summary", "tool_choice"}
)


@dataclass(frozen=True, slots=True)
class LlmMessage:
    role: LlmRole
    content: str


@dataclass(frozen=True, slots=True)
class LlmRequest:
    task: LlmTask
    messages: tuple[LlmMessage, ...]
    max_output_tokens: int
    system: str = ""
    temperature: float = 0.2
    # A JSON schema the reply must follow (spec component 12), already flat and null-free; see
    # `core/structured.py`. `None` = free text.
    response_schema: dict[str, Any] | None = None
    # The event-loop time (`loop.time()`) at which the caller gives up (a small-model step inside
    # its one deadline). The resilient client ends the call itself a little BEFORE that with
    # `LlmTimeoutError`, so the circuit breaker sees a hanging model as the failure it is instead of
    # a cancellation. `None` = no caller deadline (an answer that streams).
    deadline_at: float | None = None


@dataclass(frozen=True, slots=True)
class StreamStart:
    """Sent once, before the first text: which model answers and whether it is the fallback."""

    model: str
    fallback_used: bool = False


@dataclass(frozen=True, slots=True)
class TextDelta:
    text: str


@dataclass(frozen=True, slots=True)
class Usage:
    """Token counts as the provider reports them (`None` when it does not)."""

    tokens_in: int | None = None
    tokens_out: int | None = None
    truncated: bool = False  # the provider stopped at the output limit


LlmEvent = StreamStart | TextDelta | Usage


@dataclass(frozen=True, slots=True)
class LlmCompletion:
    text: str
    model: str
    fallback_used: bool = False
    tokens_in: int | None = None
    tokens_out: int | None = None
    truncated: bool = False  # the provider stopped at the output limit: the text is cut short


class LlmError(Exception):
    """Base class of every failure a provider may report. Never carries prompt or answer text."""

    retryable: bool = False

    def __init__(self, message: str = "", *, retryable: bool | None = None) -> None:
        super().__init__(message or type(self).__name__)
        if retryable is not None:
            self.retryable = retryable


class LlmRateLimitedError(LlmError):
    """HTTP 429 or the provider's own quota error."""

    retryable = True


class LlmTimeoutError(LlmError):
    """No answer (or no further data) in time."""

    retryable = True


class LlmUnavailableError(LlmError):
    """The provider is down, unreachable or misconfigured. Retryable only for 5xx and transport
    failures; a rejected key or an unknown model is not worth another attempt."""

    retryable = True


class LlmCircuitOpenError(LlmUnavailableError):
    """The provider was skipped without a call because its circuit breaker is open. Not retryable:
    a caller that retries after a pause would only wait for nothing. After the cooldown one call
    gets a trial; a call that is refused at the same moment may well succeed a little later."""

    retryable = False


class LlmSafetyBlockedError(LlmError):
    """The provider refused the prompt or stopped the answer for safety reasons. Not retried."""

    retryable = False


class LlmClient(Protocol):
    def model_for(self, task: LlmTask) -> str:
        """The model that serves `task` (what `meta.model` reports)."""
        ...

    def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]: ...

    async def complete(self, request: LlmRequest) -> LlmCompletion: ...


async def collect(client_name: str, events: AsyncGenerator[LlmEvent, None]) -> LlmCompletion:
    """Reads a whole stream into one completion (the rewrite is not streamed to anyone)."""
    parts: list[str] = []
    model = client_name
    fallback_used = False
    tokens_in: int | None = None
    tokens_out: int | None = None
    truncated = False
    async for event in events:
        if isinstance(event, TextDelta):
            parts.append(event.text)
        elif isinstance(event, StreamStart):
            model, fallback_used = event.model, event.fallback_used
        else:
            tokens_in, tokens_out, truncated = event.tokens_in, event.tokens_out, event.truncated
    return LlmCompletion("".join(parts), model, fallback_used, tokens_in, tokens_out, truncated)
