"""The tool half of a turn (spec 5.1 step 9, docs/plan/M6.md): decides whether the tool loop runs
and what its outcome means for the turn.

For `file_lookup`, `document_summary` and `admin_query` the offered tools are the intent's pool
intersected with `allowedTools` (and `get_audit_stats` only for an Admin). Nothing offered, no
context token or no executor means no loop and the M5 path, unchanged. Otherwise the loop runs and
the turn becomes one of four things:

* `fall_back`: no tool call succeeded (the model said "no tool", its reply was unusable, the first
  call failed): the caller goes the M5 way. Nothing is lost.
* `answer`: at least one call succeeded: the caller answers from the results (main model).
* `summarize`: `summarize_document` found a document that is ready: its chunks were read through the
  same permission filter as a search (the document id AND `allowedFolderIds`), and the caller
  continues with the M5 summary path and normal citations.
* `not_found`: that read came back empty: the same fixed "not found" as any empty retrieval.

`tool` events are passed through as they happen; the result is always the last item. The context
token is only handed to the loop's executor: it is not stored, logged or put in a result."""

import uuid
from collections.abc import AsyncGenerator
from contextlib import aclosing
from dataclasses import dataclass
from typing import Final, Literal

from app.adapters.llm.base import LlmClient
from app.adapters.tools.base import ToolExecutor
from app.adapters.vectorstore.base import VectorStore
from app.core.chat_models import ChatRequest, ToolEvent
from app.core.history import window
from app.core.prompt_builder import PromptBuilder
from app.core.retrieval import RetrievedChunk, read_document
from app.core.structured import TRANSIENT_RETRY_DELAY_SECONDS
from app.core.tool_loop import MAX_ITERATIONS, LoopResult, ToolLoop
from app.core.tools import offered_tools
from app.correlation import correlation_id_var

TOOL_INTENTS: Final = frozenset({"file_lookup", "document_summary", "admin_query"})

ToolTurnAction = Literal["fall_back", "answer", "summarize", "not_found"]


@dataclass(frozen=True, slots=True)
class ToolTurnConfig:
    max_iterations: int = MAX_ITERATIONS
    tool_timeout_seconds: float = 10.0
    choice_deadline_seconds: float | None = 10.0  # the small-model limit, one deadline per choice
    retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS
    summary_top_k: int = 10  # how many chunks of a summarised document are read


@dataclass(frozen=True, slots=True)
class ToolTurnResult:
    action: ToolTurnAction
    results: tuple[str, ...] = ()  # the lines of every call (for `answer`)
    chunks: tuple[RetrievedChunk, ...] = ()  # the document's chunks (for `summarize`)
    flags: tuple[str, ...] = ()
    tokens_in: int = 0
    tokens_out: int = 0
    rejected_hits: int = 0  # chunks a faulty store returned outside the filter (dropped)
    partial: bool = False  # the document has more chunks than were read (`summary_top_k`)


class ToolTurn:
    def __init__(
        self,
        *,
        llm: LlmClient,
        prompts: PromptBuilder,
        executor: ToolExecutor,
        store: VectorStore,
        config: ToolTurnConfig | None = None,
    ) -> None:
        self._loop = ToolLoop(llm=llm, prompts=prompts, executor=executor)
        self._store = store
        self._config = config or ToolTurnConfig()

    @staticmethod
    def offered(request: ChatRequest, intent: str) -> tuple[str, ...]:
        """The tools this turn may use. Empty when there is no context token to call them with."""
        if not request.context_token:
            return ()
        return offered_tools(intent, request.allowed_tools, request.user.role)

    async def run(
        self, request: ChatRequest, intent: str
    ) -> AsyncGenerator[ToolEvent | ToolTurnResult, None]:
        offered = self.offered(request, intent)
        token = request.context_token
        if not offered or not token:
            yield ToolTurnResult("fall_back")
            return

        config = self._config
        outcome: LoopResult | None = None
        async with aclosing(
            self._loop.run(
                question=request.question,
                recent=window(request.history.messages),
                offered=offered,
                context_token=token,
                correlation_id=correlation_id_var.get() or request.correlation_id or "",
                max_iterations=config.max_iterations,
                tool_timeout_seconds=config.tool_timeout_seconds,
                choice_deadline_seconds=config.choice_deadline_seconds,
                retry_delay_seconds=config.retry_delay_seconds,
            )
        ) as events:
            async for event in events:
                if isinstance(event, ToolEvent):
                    yield event
                else:
                    outcome = event
        if outcome is None:  # the loop always ends with its result
            raise RuntimeError("the tool loop ended without a result")
        yield await self._decide(request, outcome)

    async def _decide(self, request: ChatRequest, outcome: LoopResult) -> ToolTurnResult:
        def result(
            action: ToolTurnAction,
            *,
            results: tuple[str, ...] = (),
            chunks: tuple[RetrievedChunk, ...] = (),
            rejected_hits: int = 0,
            partial: bool = False,
        ) -> ToolTurnResult:
            return ToolTurnResult(
                action,
                results=results,
                chunks=chunks,
                flags=outcome.flags,
                tokens_in=outcome.tokens_in,
                tokens_out=outcome.tokens_out,
                rejected_hits=rejected_hits,
                partial=partial,
            )

        if not outcome.used:
            return result("fall_back")
        if outcome.document_id is None:
            return result("answer", results=tuple(record.line for record in outcome.records))

        # `summarize_document` resolved a ready document: read ITS chunks, inside the folders the
        # caller may read. .NET authorised it; the vector filter is the second gate.
        read = await read_document(
            store=self._store,
            document_id=uuid.UUID(outcome.document_id),
            allowed_folder_ids=request.allowed_folder_ids,
            limit=self._config.summary_top_k + 1,  # one more: that is how a longer document shows
        )
        if not read.chunks:
            return result("not_found", rejected_hits=read.rejected_hits)
        kept = read.chunks[: self._config.summary_top_k]
        return result(
            "summarize",
            chunks=tuple(kept),
            rejected_hits=read.rejected_hits,
            partial=len(read.chunks) > len(kept),
        )
