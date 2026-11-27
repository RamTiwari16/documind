"""A scriptable LLM for tests and for trying the service without a key (spec 4.3).

Each call takes the next item of the script (or asks `responder` when the script is empty). An
item says which text chunks to stream and, optionally, which error to raise after them, so a test
can fail a call before the first token, after some tokens, or never. Every request is recorded as
it arrived, so a test can assert on exactly what reached the model (the permission tests do).
"""

from collections.abc import AsyncGenerator, Callable, Sequence
from dataclasses import dataclass, field

from app.adapters.llm.base import (
    LlmCompletion,
    LlmError,
    LlmEvent,
    LlmRequest,
    LlmTask,
    TextDelta,
    Usage,
    collect,
)
from app.core.routing import RoutingTable


@dataclass(frozen=True, slots=True)
class FakeTurn:
    """One scripted call: stream `chunks`, then raise `error` (if any) or report `usage`."""

    chunks: tuple[str, ...] = ()
    error: LlmError | None = None
    tokens_in: int | None = None
    tokens_out: int | None = None
    truncated: bool = False


def reply(*chunks: str, tokens_in: int | None = None, tokens_out: int | None = None) -> FakeTurn:
    return FakeTurn(chunks=tuple(chunks), tokens_in=tokens_in, tokens_out=tokens_out)


def fail(error: LlmError, *, after: Sequence[str] = ()) -> FakeTurn:
    """A call that streams `after` and then fails with `error` (before the first token if empty)."""
    return FakeTurn(chunks=tuple(after), error=error)


Responder = Callable[[LlmRequest], FakeTurn | str]


@dataclass(slots=True)
class FakeLlmClient:
    script: list[FakeTurn] = field(default_factory=list)
    responder: Responder | None = None
    main_model: str = "fake-main"
    small_model: str = "fake-small"
    routes: RoutingTable = field(default_factory=RoutingTable.default)
    requests: list[LlmRequest] = field(default_factory=list)

    def model_for(self, task: LlmTask) -> str:
        return self.small_model if self.routes.tier_for(task) == "small" else self.main_model

    @property
    def calls(self) -> int:
        return len(self.requests)

    def prompts(self, task: LlmTask | None = None) -> list[str]:
        """Everything each request carried (system text and every message), one string per call."""
        return [
            "\n".join([request.system, *(message.content for message in request.messages)])
            for request in self.requests
            if task is None or request.task == task
        ]

    def _next_turn(self, request: LlmRequest) -> FakeTurn:
        self.requests.append(request)
        if self.script:
            return self.script.pop(0)
        if self.responder is not None:
            answer = self.responder(request)
            return reply(answer) if isinstance(answer, str) else answer
        raise AssertionError("the fake LLM was called with nothing scripted")

    async def stream(self, request: LlmRequest) -> AsyncGenerator[LlmEvent, None]:
        turn = self._next_turn(request)
        for chunk in turn.chunks:
            yield TextDelta(chunk)
        if turn.error is not None:
            raise turn.error
        yield Usage(turn.tokens_in, turn.tokens_out, turn.truncated)

    async def complete(self, request: LlmRequest) -> LlmCompletion:
        return await collect(self.model_for(request.task), self.stream(request))
