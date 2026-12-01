"""One chat turn, from the request to the last SSE event (spec 5.1 steps 3 to 14; M5: ADR-017).

The order of the work is the order of the spec, and it is what makes the permission rule hold
(rule 4: the LLM never decides access; filtering happens before any text reaches it):

1. Flag an injection-looking question (flagged, never refused) and a question that holds PII
   (flagged, never masked, never logged).
2. A harmful request gets the fixed refusal and no model is called.
3. Classify the intent on the user's ORIGINAL words (small model, JSON schema). The label only
   chooses among things the caller may already do. When there is history, the follow-up rewrite
   (step 4) is started at the same moment: it needs only the history and the question, so it no
   longer waits for the label (a document question waits for the longer of the two calls, not
   for both). A turn that does not reach the document path cancels it; a rewrite still running is
   not counted, one that had already finished is (the call was made):
   * `memory_update` (with a trigger phrase in the question): the memory rules decide; a `memory`
     event and a fixed confirmation, or a fixed refusal. No search, no answer model.
   * `identity`, `app_help`, `small_talk`, `admin_query`: a fixed text, no model, no search.
   * `out_of_scope`: a fixed refusal.
   * `document_question`, `document_summary`, `file_lookup`: the document path below.
4. Document path. Use the rewrite of a follow-up (a standalone question), only when there is
   history.
   Narrow by the folder hint (only ever a subset of `allowedFolderIds`). Embed the question and
   retrieve **inside the allowed folders only**; an empty list means no embedding, no store call
   and no chunks.
5. No chunk above the score threshold: the fixed "not found" text, **without calling the LLM**.
6. Fit the summary, history, chunks and memories into the token budget.
7. Build the prompt (a fresh canary per turn) and stream the model through the output filter and
   then the PII masker.
8. Judge the whole answer: canary leak or no valid citation means `error`, otherwise `citations`.
9. After a good answer, if more than the trigger number of messages are not summarised yet, the
   history summary is refreshed (best effort) and sent as a `summary` event; then `done`.

M6 (docs/plan/M6.md): for `file_lookup`, `document_summary` and `admin_query`, when the caller may
use at least one of the intent's tools, a tool loop runs first (`tool_turn.py`). Nothing gathered
means the steps above, unchanged. A tool result is answered from (main model, streamed through the
same output filter and PII masker); a `summarize_document` result that is ready continues with the
document's own chunks at step 6.

Events (`chat_models.py`): `tool` events as the loop works, then `meta`, then `token`s, `citations`,
`memory`, `summary`, `done`; or `error`. (Without tools `meta` is first, as before.) After streamed
tokens an `error` means "discard what was streamed": the filter's last check can only run when the
answer is complete. Nothing here logs the question, the
answer, a memory, a summary or chunk text. A PII detector that fails fails the turn (closed): text
is never released unchecked.
"""

import asyncio
import logging
from collections.abc import AsyncGenerator, Callable, Sequence
from contextlib import aclosing
from dataclasses import dataclass, field
from typing import Final
from uuid import UUID

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.llm.base import (
    LlmClient,
    LlmError,
    LlmMessage,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTask,
    LlmTimeoutError,
    StreamStart,
    TextDelta,
    Usage,
)
from app.adapters.pii.base import PiiDetector
from app.adapters.tools.base import ToolExecutor
from app.adapters.vectorstore.base import VectorStore
from app.core import guardrails
from app.core.chat_models import (
    ChatEvent,
    ChatRequest,
    CitationsEvent,
    DoneEvent,
    ErrorEvent,
    HistoryMessage,
    MemoryEvent,
    MetaEvent,
    SummaryEvent,
    TokenEvent,
    ToolEvent,
)
from app.core.citations import build_citations
from app.core.context_budget import BudgetLimits, fit_context
from app.core.direct_replies import direct_reply, memory_reply
from app.core.fallback import Language, error_message, not_found_message, refusal_message
from app.core.history import window
from app.core.injection import scan as scan_for_injection
from app.core.intent import (
    DEFAULT_MIN_CONFIDENCE,
    FolderHintResult,
    Handler,
    IntentOutcome,
    classify_intent,
    resolve_folder_hint,
    route,
)
from app.core.memory_rules import MemoryVerdict, decide_memory, has_trigger
from app.core.output_filter import OutputFilter, Verdict
from app.core.pii import PiiStreamMasker, mask
from app.core.prompt_builder import PromptBuilder, QaMode, new_canary, prepare_summary
from app.core.retrieval import RetrievalResult, RetrievedChunk, retrieve
from app.core.rewrite import RewriteOutcome, needs_rewrite, rewrite_question
from app.core.structured import TRANSIENT_RETRY_DELAY_SECONDS
from app.core.summary import SUMMARY_TRIGGER_MESSAGES, needs_summary, refresh_summary
from app.core.tokens import estimate_tokens
from app.services.tool_turn import TOOL_INTENTS, ToolTurn, ToolTurnConfig, ToolTurnResult

logger = logging.getLogger(__name__)

NO_MODEL: Final = "none"  # `meta.model` and `meta.templateVersion` when no LLM is involved
DIRECT_VERSION: Final = "direct.v1"  # `meta.templateVersion` of a fixed reply

# Handlers that never search: the early follow-up rewrite is of no use to them.
_NO_SEARCH_HANDLERS: Final = frozenset({Handler.REFUSE, Handler.DIRECT, Handler.MEMORY})

_MEMORY_VERDICT_FLAGS: Final[dict[MemoryVerdict, str]] = {
    MemoryVerdict.PII: guardrails.MEMORY_REJECTED_PII,
    MemoryVerdict.INJECTION: guardrails.MEMORY_REJECTED_INJECTION,
    MemoryVerdict.DUPLICATE: guardrails.MEMORY_DUPLICATE,
    MemoryVerdict.LIMIT: guardrails.MEMORY_LIMIT_REACHED,
}


@dataclass(frozen=True, slots=True)
class ChatConfig:
    top_k: int = 6
    # Cosine similarity below which a chunk is not "relevant". A starting point for e5 vectors,
    # which sit in a narrow high band; the M7 evaluation measures the real value.
    score_threshold: float = 0.78
    limits: BudgetLimits = field(default_factory=BudgetLimits)
    temperature: float = 0.2
    # M5 (ADR-017, ADR-018).
    summary_top_k: int = 10  # a "summarise ..." request reads this many chunks
    summary_trigger_messages: int = SUMMARY_TRIGGER_MESSAGES
    intent_min_confidence: float = DEFAULT_MIN_CONFIDENCE
    mask_answers: bool = True  # Aadhaar, PAN, e-mail and phone numbers in an answer
    # The classifier, the rewrite and the summary each get ONE deadline (the small-model timeout)
    # for all their calls, which may include one retry of a transient error after a short pause.
    small_model_seconds: float | None = 10.0
    transient_retry_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS
    # M6: the tool loop (spec 5.2: at most three iterations, ten seconds per tool call).
    tool_timeout_seconds: float = 10.0
    tool_max_iterations: int = 3


@dataclass(slots=True)
class _Turn:
    """What the turn has learned so far (the flags travel in `done`)."""

    language: Language
    intent: str = "document_question"
    flags: list[str] = field(default_factory=list)
    tokens_in: int = 0
    tokens_out: int = 0
    meta_sent: bool = False
    answered: bool = False  # the model's answer was shown and judged good: `done` is still to come
    fallback_used: bool = False
    # The follow-up rewrite, started with the intent classifier (see the module docstring).
    rewrite: asyncio.Future[RewriteOutcome] | None = None

    def flag(self, name: str) -> None:
        if name not in self.flags:
            self.flags.append(name)

    def unflag(self, name: str) -> None:
        if name in self.flags:
            self.flags.remove(name)

    def spend(self, tokens_in: int | None, tokens_out: int | None) -> None:
        self.tokens_in += tokens_in or 0
        self.tokens_out += tokens_out or 0

    def done(self, *, fallback_used: bool = False) -> DoneEvent:
        return DoneEvent(self.tokens_in, self.tokens_out, fallback_used, tuple(self.flags))

    def discard_rewrite(self) -> None:
        """A rewrite nobody is going to use (the turn went another way, ended, or the client left).

        Still running: cancelled, and its tokens are not counted (the call is abandoned). Already
        finished: its tokens are counted, because the call was made. Failed: only the type of the
        error is logged, and the outcome is marked as retrieved so nothing warns about it later."""
        pending, self.rewrite = self.rewrite, None
        if pending is None:
            return
        if not pending.done():
            pending.cancel()
            return
        if pending.cancelled():
            return
        error = pending.exception()
        if error is not None:
            logger.warning("unused follow-up rewrite failed: %s", type(error).__name__)
            return
        used = pending.result()
        self.spend(used.tokens_in, used.tokens_out)


class ChatOrchestrator:
    def __init__(
        self,
        *,
        embedder: EmbeddingModel,
        store: VectorStore,
        llm: LlmClient,
        pii: PiiDetector,
        prompts: PromptBuilder | None = None,
        config: ChatConfig | None = None,
        canary_factory: Callable[[], str] = new_canary,
        tools: ToolExecutor | None = None,
    ) -> None:
        self._embedder = embedder
        self._store = store
        self._llm = llm
        self._pii = pii
        self._prompts = prompts or PromptBuilder()
        self._config = config or ChatConfig()
        self._canary_factory = canary_factory
        # Without an executor (no `TOOLS_BASE_URL`) no tool is ever offered: the M5 behaviour.
        self._tool_turn: ToolTurn | None = None
        if tools is not None:
            self._tool_turn = ToolTurn(
                llm=llm,
                prompts=self._prompts,
                executor=tools,
                store=store,
                config=ToolTurnConfig(
                    max_iterations=self._config.tool_max_iterations,
                    tool_timeout_seconds=self._config.tool_timeout_seconds,
                    choice_deadline_seconds=self._config.small_model_seconds,
                    retry_delay_seconds=self._config.transient_retry_seconds,
                    summary_top_k=self._config.summary_top_k,
                ),
            )

    async def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]:
        """The events of one turn. An unexpected failure (a PII detector that raises included)
        becomes `error internal_error`: never a stack trace, never a half-open stream."""
        turn = _Turn(language=request.user.language)
        try:
            async with aclosing(self._turn(request, turn)) as events:
                async for event in events:
                    if isinstance(event, MetaEvent):
                        turn.meta_sent = True
                    yield event
        except Exception as exc:
            logger.error("chat turn failed: %s", type(exc).__name__)
            if not turn.meta_sent:
                yield MetaEvent(NO_MODEL, NO_MODEL)
            yield self._error("internal_error", turn)
        finally:
            turn.discard_rewrite()  # whatever ended the turn: an error, a refusal, a client gone

    # ---- the turn -----------------------------------------------------------------------------

    async def _turn(self, request: ChatRequest, turn: _Turn) -> AsyncGenerator[ChatEvent, None]:
        for flag in guardrails.question_flags(request.question):
            turn.flag(flag)
        if self._pii.find(request.question):  # flagged only: a lookup by PAN must still work
            turn.flag(guardrails.INPUT_PII_DETECTED)

        if guardrails.is_harmful(request.question):
            turn.flag(guardrails.INPUT_HARMFUL)
            turn.intent = "out_of_scope"
            yield MetaEvent(NO_MODEL, DIRECT_VERSION, turn.intent)
            yield TokenEvent(refusal_message(turn.language))
            yield turn.done()
            return

        history = window(request.history.messages)
        if needs_rewrite(history):
            # In flight while the classifier runs: it needs only the history and the question.
            turn.rewrite = asyncio.ensure_future(self._rewrite_call(request, history))
        outcome = await classify_intent(
            llm=self._llm,
            prompts=self._prompts,
            question=request.question,
            history=history,
            min_confidence=self._config.intent_min_confidence,
            deadline_seconds=self._config.small_model_seconds,
            retry_delay_seconds=self._config.transient_retry_seconds,
        )
        turn.spend(outcome.tokens_in, outcome.tokens_out)
        if outcome.flag:
            turn.flag(outcome.flag)
        turn.intent = self._effective_intent(request, outcome)

        handler = route(turn.intent)
        if self._tool_turn is not None and turn.intent in TOOL_INTENTS:
            result: ToolTurnResult | None = None
            async with aclosing(self._tool_turn.run(request, turn.intent)) as tool_events:
                async for tool_event in tool_events:
                    if isinstance(tool_event, ToolEvent):
                        yield tool_event
                    else:
                        result = tool_event
            if result is not None:
                self._absorb(turn, result)
                if result.action != "fall_back":
                    turn.discard_rewrite()  # answered from the tools: no search will use it
                    async for event in self._after_tools(request, result, turn):
                        yield event
                    return
        if handler in _NO_SEARCH_HANDLERS:
            turn.discard_rewrite()
        if handler is Handler.REFUSE:
            turn.flag(guardrails.OUT_OF_SCOPE)
            async for event in self._fixed_reply(direct_reply(turn.intent, request.user), turn):
                yield event
        elif handler is Handler.DIRECT:
            async for event in self._fixed_reply(direct_reply(turn.intent, request.user), turn):
                yield event
        elif handler is Handler.MEMORY:
            async for event in self._memory(request, outcome, turn):
                yield event
        else:
            async for event in self._documents(request, outcome, handler, turn):
                yield event

    @staticmethod
    def _effective_intent(request: ChatRequest, outcome: IntentOutcome) -> str:
        """A memory is saved only on an explicit request: the label alone is not enough."""
        if outcome.intent == "memory_update" and not has_trigger(request.question):
            return "document_question"
        return outcome.intent

    # ---- fixed replies and memories -----------------------------------------------------------

    async def _fixed_reply(
        self, text: str, turn: _Turn, *, then: ChatEvent | None = None
    ) -> AsyncGenerator[ChatEvent, None]:
        """A turn with no model: the text goes through the output filter (no citation required:
        a hostile display name cannot become a link) and the PII masker, then `then` (a `memory`
        event) and `done`."""
        yield MetaEvent(NO_MODEL, DIRECT_VERSION, turn.intent)
        output_filter = OutputFilter(
            canary=self._canary_factory(), valid_citations=frozenset(), require_citation=False
        )
        shown = output_filter.feed(text) + output_filter.finish()
        if output_filter.verdict is not Verdict.OK:
            yield self._error("answer_blocked", turn)
            return
        if output_filter.sanitized:
            turn.flag(guardrails.OUTPUT_SANITIZED)
        if self._config.mask_answers:
            masked = mask(shown, self._pii)
            if masked != shown:
                turn.flag(guardrails.ANSWER_PII_MASKED)
            shown = masked
        if shown:
            yield TokenEvent(shown)
        if then is not None:
            yield then
        yield turn.done()

    async def _memory(
        self, request: ChatRequest, outcome: IntentOutcome, turn: _Turn
    ) -> AsyncGenerator[ChatEvent, None]:
        turn.flag(guardrails.MEMORY_REQUESTED)
        decision = decide_memory(
            question=request.question,
            proposed=outcome.memory,
            existing=[memory.text for memory in request.memories],
            pii=self._pii,
        )
        flag = _MEMORY_VERDICT_FLAGS.get(decision.verdict)
        if flag:
            turn.flag(flag)
        saved = MemoryEvent(decision.text) if decision.verdict is MemoryVerdict.SAVE else None
        reply = memory_reply(decision.verdict, turn.language)
        async for event in self._fixed_reply(reply, turn, then=saved):
            yield event

    # ---- the document path --------------------------------------------------------------------

    async def _rewrite_call(
        self, request: ChatRequest, history: Sequence[HistoryMessage]
    ) -> RewriteOutcome:
        """The follow-up rewrite (never raises for a model failure: the user's own words are used).
        With no history it makes no call at all."""
        return await rewrite_question(
            llm=self._llm,
            prompts=self._prompts,
            history=history,
            question=request.question,
            deadline_seconds=self._config.small_model_seconds,
            retry_delay_seconds=self._config.transient_retry_seconds,
        )

    async def _documents(
        self, request: ChatRequest, outcome: IntentOutcome, handler: Handler, turn: _Turn
    ) -> AsyncGenerator[ChatEvent, None]:
        hint = self._folder_hint(request, outcome, turn)

        history = window(request.history.messages)
        pending, turn.rewrite = turn.rewrite, None
        if pending is None:  # no history, so this makes no model call
            rewrite = await self._rewrite_call(request, history)
        else:
            rewrite = await pending
            if rewrite.circuit_open:
                # Refused at once, with no call: after a cooldown the classifier beside it took the
                # breaker's single trial call. If that call succeeded the breaker is closed now, so
                # ask once more (still open: it is refused again at once, with no call and no wait).
                rewrite = await self._rewrite_call(request, history)
        turn.spend(rewrite.tokens_in, rewrite.tokens_out)
        question = rewrite.question
        if rewrite.flag:
            turn.flag(rewrite.flag)

        is_summary = handler is Handler.RAG_SUMMARY
        top_k = self._config.summary_top_k if is_summary else self._config.top_k
        retrieved = await self._retrieve(question, hint.folder_ids, top_k)
        if retrieved.rejected_hits:
            turn.flag(
                guardrails.RETRIEVAL_FILTER_VIOLATION
            )  # before any retry replaces `retrieved`
        narrowed = set(hint.folder_ids) != set(request.allowed_folder_ids)
        hint_applied = hint.flag == guardrails.FOLDER_HINT_APPLIED
        if not retrieved.chunks and hint_applied and narrowed:
            # The hint narrowed the search to nothing useful: ask once more on everything the
            # caller may read (still inside `allowedFolderIds`), with the same query vector, and
            # say the hint did not help.
            hint_applied = False  # the narrowing is undone: the prompt must not name the folder
            turn.unflag(guardrails.FOLDER_HINT_APPLIED)
            turn.flag(guardrails.FOLDER_HINT_IGNORED)
            retrieved = await self._retrieve(
                question, request.allowed_folder_ids, top_k, vector=retrieved.vector
            )
            if retrieved.rejected_hits:
                turn.flag(guardrails.RETRIEVAL_FILTER_VIOLATION)
        if not retrieved.chunks:
            async for event in self._not_found(turn):
                yield event
            return
        folder_line = self._named_folders(request, hint) if hint_applied else ""
        async for event in self._answer_from_chunks(
            request,
            turn,
            question=question,
            chunks=retrieved.chunks,
            handler=handler,
            history=history,
            folder_line=folder_line,
        ):
            yield event

    async def _answer_from_chunks(
        self,
        request: ChatRequest,
        turn: _Turn,
        *,
        question: str,
        chunks: Sequence[RetrievedChunk],
        handler: Handler,
        history: Sequence[HistoryMessage],
        folder_line: str,
        partial: bool = False,
    ) -> AsyncGenerator[ChatEvent, None]:
        """Steps 6 to 9 for chunks that are already readable and relevant: fit the budget, build the
        prompt, stream the answer through the filter and the masker, then refresh the history
        summary
        and send `done`. Shared by the search path and the `summarize_document` tool path."""
        is_summary = handler is Handler.RAG_SUMMARY
        canary = self._canary_factory()
        limits = self._config.limits
        fallback_message = not_found_message(turn.language)
        memories = [memory.text for memory in request.memories]
        mode: QaMode = "lookup" if handler is Handler.RAG_LOOKUP else "answer"
        # The summarise prompt has no summary block: the summary is not budgeted for it.
        summary = "" if is_summary else prepare_summary(request.history.summary or "")

        def system_text(kept_memories: Sequence[str]) -> str:
            return self._prompts.render_system(
                user=request.user,
                memories=kept_memories,
                canary=canary,
                fallback_message=fallback_message,
                field_chars=limits.user_field_chars,
            )

        def user_text(chunks: Sequence[RetrievedChunk], kept_summary: str) -> str:
            if is_summary:
                return self._prompts.render_summarize(
                    chunks=chunks, question=question, partial=partial
                )
            return self._prompts.render_qa(
                chunks=chunks,
                question=question,
                summary=kept_summary,
                mode=mode,
                folder=folder_line,
            )

        fitted = fit_context(
            limits=limits,
            system_tokens=estimate_tokens(system_text([])),
            question_tokens=estimate_tokens(user_text([], "")),
            chunks=chunks,
            history=history,
            memories=memories,
            summary=summary,
        )
        if fitted.trimmed:
            turn.flag(guardrails.CONTEXT_TRIMMED)
        if not fitted.chunks:
            async for event in self._not_found(turn):
                yield event
            return
        if any(_looks_injected(chunk) for chunk in fitted.chunks):
            turn.flag(guardrails.CHUNK_INJECTION_SUSPECTED)

        task: LlmTask = "summarize" if is_summary else "answer"
        llm_request = LlmRequest(
            task=task,
            system=system_text(fitted.memories),
            messages=(
                *(LlmMessage(message.role, message.content) for message in fitted.history),
                LlmMessage("user", user_text(fitted.chunks, fitted.summary)),
            ),
            max_output_tokens=limits.answer,
            temperature=self._config.temperature,
        )
        # `aclosing`: closing this generator must close the model stream too, or a client that
        # leaves would leave the upstream call running.
        async with aclosing(self._answer(llm_request, fitted.chunks, canary, turn)) as events:
            async for event in events:
                yield event
        if not turn.answered:
            return  # an error or a refusal already ended the turn
        summary_event = await self._refresh_summary(request, turn)
        if summary_event is not None:
            yield summary_event
        yield turn.done(fallback_used=turn.fallback_used)

    # ---- the tool path (M6) -------------------------------------------------------------------

    @staticmethod
    def _absorb(turn: _Turn, result: ToolTurnResult) -> None:
        """What the loop spent and flagged becomes part of the turn."""
        for flag in result.flags:
            turn.flag(flag)
        turn.spend(result.tokens_in, result.tokens_out)
        if result.rejected_hits:
            turn.flag(guardrails.RETRIEVAL_FILTER_VIOLATION)

    async def _after_tools(
        self, request: ChatRequest, result: ToolTurnResult, turn: _Turn
    ) -> AsyncGenerator[ChatEvent, None]:
        if result.action == "not_found":
            async for event in self._not_found(turn):
                yield event
        elif result.action == "summarize":
            # `summarize_document` resolved a ready document: the M5 summary path on ITS chunks,
            # with the normal prompt, citations and history-summary refresh.
            async for event in self._answer_from_chunks(
                request,
                turn,
                question=request.question,
                chunks=result.chunks,
                handler=Handler.RAG_SUMMARY,
                history=window(request.history.messages),
                folder_line="",
                partial=result.partial,
            ):
                yield event
        else:
            async for event in self._tool_answer(request, result, turn):
                yield event

    async def _tool_answer(
        self, request: ChatRequest, result: ToolTurnResult, turn: _Turn
    ) -> AsyncGenerator[ChatEvent, None]:
        """The answer from the results of the tools (main model). The results are fenced, declared
        untrusted and already cleaned; the answer goes through the same output filter (no citation
        is required: there are no documents) and PII masker as every other answer, with the same
        canary and error handling."""
        canary = self._canary_factory()
        limits = self._config.limits
        history = window(request.history.messages)
        memories = [memory.text for memory in request.memories]

        def system_text(kept_memories: Sequence[str]) -> str:
            return self._prompts.render_system_tools(
                user=request.user,
                memories=kept_memories,
                canary=canary,
                field_chars=limits.user_field_chars,
            )

        # The results share the budget of the documents: when they are too long the oldest go first
        # (the last call is the most specific), and the last one stays, whatever its size (it is
        # already cut to its caps).
        lines = list(result.results)
        while len(lines) > 1 and sum(estimate_tokens(line) for line in lines) > limits.documents:
            lines.pop(0)
            turn.flag(guardrails.CONTEXT_TRIMMED)
        user_text = self._prompts.render_tools_answer(question=request.question, results=lines)
        fitted = fit_context(
            limits=limits,
            system_tokens=estimate_tokens(system_text([])),
            question_tokens=estimate_tokens(user_text),
            chunks=[],
            history=history,
            memories=memories,
        )
        if fitted.trimmed:
            turn.flag(guardrails.CONTEXT_TRIMMED)
        llm_request = LlmRequest(
            task="answer",
            system=system_text(fitted.memories),
            messages=(
                *(LlmMessage(message.role, message.content) for message in fitted.history),
                LlmMessage("user", user_text),
            ),
            max_output_tokens=limits.answer,
            temperature=self._config.temperature,
        )
        async with aclosing(
            self._answer(
                llm_request,
                (),
                canary,
                turn,
                grounded=False,
                version=self._prompts.tools_answer_version,
            )
        ) as events:
            async for event in events:
                yield event
        if turn.answered:
            yield turn.done(fallback_used=turn.fallback_used)

    def _folder_hint(
        self, request: ChatRequest, outcome: IntentOutcome, turn: _Turn
    ) -> FolderHintResult:
        """`allowedFolderIds` narrowed by the classifier's folder hint: always a subset of it."""
        hint = resolve_folder_hint(
            hint=outcome.folder,
            folders=request.folders,
            allowed_folder_ids=request.allowed_folder_ids,
        )
        if hint.flag:
            turn.flag(hint.flag)
        return hint

    @staticmethod
    def _named_folders(request: ChatRequest, hint: FolderHintResult) -> str:
        """The names of the folders the search was narrowed to, from the readable folder list (never
        from the user's text), for the answer prompt."""
        chosen = set(hint.folder_ids)
        names = [info.name for info in request.folders if info.id in chosen]
        return ", ".join(dict.fromkeys(name.strip() for name in names if name.strip()))

    async def _retrieve(
        self,
        question: str,
        folders: Sequence[UUID],
        top_k: int,
        vector: Sequence[float] | None = None,
    ) -> RetrievalResult:
        return await retrieve(
            embedder=self._embedder,
            store=self._store,
            query=question,
            allowed_folder_ids=folders,
            top_k=top_k,
            score_threshold=self._config.score_threshold,
            vector=vector,
        )

    async def _not_found(self, turn: _Turn) -> AsyncGenerator[ChatEvent, None]:
        """No readable chunk is relevant: the fixed message, no LLM call (spec 5.1 step 10)."""
        turn.flag(guardrails.NO_RELEVANT_CHUNKS)
        yield MetaEvent(NO_MODEL, NO_MODEL, turn.intent)
        yield TokenEvent(not_found_message(turn.language))
        yield turn.done()

    async def _answer(
        self,
        request: LlmRequest,
        chunks: Sequence[RetrievedChunk],
        canary: str,
        turn: _Turn,
        *,
        grounded: bool = True,
        version: str | None = None,
    ) -> AsyncGenerator[ChatEvent, None]:
        """Streams the model's answer. When it ends well it sets `turn.answered` and yields no
        `done` (the caller may add a `summary` event first); a refusal yields `done` itself.

        `grounded` is for an answer from documents: it must cite them and ends with a `citations`
        event. An answer from tool results (M6) has no documents: no citation is required and no
        `citations` event is sent, but links, images, HTML, a canary leak and PII are handled the
        same. `version` is the template version reported in `meta`."""
        model = self._llm.model_for(request.task)
        fallback_used = False
        usage: Usage | None = None
        raw_characters = 0
        streamed = False
        meta_sent = False
        output_filter = OutputFilter(
            canary=canary,
            valid_citations={chunk.n for chunk in chunks},
            require_citation=grounded,
        )
        masker = PiiStreamMasker(self._pii) if self._config.mask_answers else None
        version = version or self._prompts.system_version

        try:
            async with aclosing(self._llm.stream(request)) as events:
                async for event in events:
                    if isinstance(event, StreamStart):
                        model, fallback_used = event.model, event.fallback_used
                    elif isinstance(event, Usage):
                        usage = event
                    elif isinstance(event, TextDelta):
                        if not meta_sent:
                            meta_sent = True
                            yield MetaEvent(model, version, turn.intent)
                        raw_characters += len(event.text)
                        settled = output_filter.feed(event.text)
                        if output_filter.leaked:
                            break  # leaving the block closes the upstream call
                        shown = masker.feed(settled) if masker else settled
                        if shown:
                            streamed = True
                            yield TokenEvent(shown)
        except LlmSafetyBlockedError:
            turn.flag(guardrails.LLM_SAFETY_BLOCKED)
            if not meta_sent:
                yield MetaEvent(model, version, turn.intent)
            if streamed:
                yield self._error("answer_blocked", turn)
                return
            yield TokenEvent(refusal_message(turn.language))
            self._count_tokens(turn, request, usage, raw_characters)
            yield turn.done(fallback_used=fallback_used)
            return
        except LlmError as error:
            if not meta_sent:
                yield MetaEvent(model, version, turn.intent)
            code = "llm_timeout" if isinstance(error, LlmTimeoutError) else "llm_unavailable"
            yield self._error(code, turn)
            return

        if not meta_sent:
            yield MetaEvent(model, version, turn.intent)
        tail = output_filter.finish()
        if output_filter.verdict is Verdict.CANARY_LEAKED:
            turn.flag(guardrails.CANARY_LEAKED)
            yield self._error("canary_leaked", turn)
            return
        if output_filter.verdict is Verdict.NO_CITATION:
            turn.flag(guardrails.ANSWER_BLOCKED)
            yield self._error("answer_blocked", turn)
            return

        # The verdict is good: what the masker still holds back is released, masked.
        rest = (masker.feed(tail) + masker.finish()) if masker else tail
        if rest:
            yield TokenEvent(rest)
        if masker is not None and masker.masked:
            turn.flag(guardrails.ANSWER_PII_MASKED)
        if output_filter.sanitized:
            turn.flag(guardrails.OUTPUT_SANITIZED)
        if grounded and not output_filter.cited:
            turn.flag(guardrails.MODEL_SAID_NOT_FOUND)
        if usage is not None and usage.truncated:
            turn.flag(guardrails.ANSWER_TRUNCATED)
        self._count_tokens(turn, request, usage, raw_characters)
        if grounded:
            yield CitationsEvent(tuple(build_citations(output_filter.cited, chunks)))
        turn.answered = True
        turn.fallback_used = fallback_used

    # ---- the history summary ------------------------------------------------------------------

    async def _refresh_summary(self, request: ChatRequest, turn: _Turn) -> SummaryEvent | None:
        """After the answer, never before the first token: when more than the trigger number of
        messages are not summarised yet, summarise the older ones. Best effort: a failure is a
        flag and the turn goes on."""
        messages = request.history.messages
        if not needs_summary(messages, trigger=self._config.summary_trigger_messages):
            return None
        try:
            outcome = await refresh_summary(
                llm=self._llm,
                prompts=self._prompts,
                previous=request.history.summary,
                messages=messages,
                deadline_seconds=self._config.small_model_seconds,
                retry_delay_seconds=self._config.transient_retry_seconds,
            )
        except Exception as exc:
            logger.warning("history summary failed: %s", type(exc).__name__)
            turn.flag(guardrails.SUMMARY_FAILED)
            return None
        turn.spend(outcome.tokens_in, outcome.tokens_out)
        turn.flag(outcome.flag)
        if outcome.text is None:
            return None
        return SummaryEvent(outcome.text, outcome.covers_messages)

    # ---- helpers ------------------------------------------------------------------------------

    def _count_tokens(
        self, turn: _Turn, request: LlmRequest, usage: Usage | None, raw_characters: int
    ) -> None:
        """Provider counts when it gives them, the local estimate otherwise."""
        prompt = request.system + "".join(message.content for message in request.messages)
        turn.tokens_in += (
            usage.tokens_in if usage and usage.tokens_in is not None else (estimate_tokens(prompt))
        )
        turn.tokens_out += (
            usage.tokens_out
            if usage and usage.tokens_out is not None
            else (raw_characters + 3) // 4
        )

    def _error(self, code: str, turn: _Turn) -> ErrorEvent:
        return ErrorEvent(code, error_message(code, turn.language))


def _looks_injected(chunk: RetrievedChunk) -> bool:
    return chunk.injection_suspected or bool(scan_for_injection(chunk.text))
