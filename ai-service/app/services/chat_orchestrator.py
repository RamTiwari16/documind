"""One chat turn, from the request to the last SSE event (spec 5.1 steps 3 to 14).

The order of the work is the order of the spec, and it is what makes the permission rule hold
(rule 4: the LLM never decides access; filtering happens before any text reaches it):

1. Flag an injection-looking question (it is flagged, never refused).
2. Rewrite a follow-up into a standalone question, only when there is history.
3. Embed the question and retrieve **inside `allowedFolderIds` only**. An empty list means no
   embedding, no store call and no chunks.
4. No chunk above the score threshold: answer with the fixed "not found" text, **without calling
   the LLM**.
5. Fit history, chunks and memories into the token budget.
6. Build the prompt (a fresh canary per turn) and stream the model through the output filter.
7. Judge the whole answer: canary leak or no valid citation means `error`, otherwise `citations`
   and `done`.

Events (`chat_models.py`): `meta` first, always, then `token`s, `citations`, `done`; or `error`.
After streamed tokens an `error` means "discard what was streamed": the filter's last check can
only run when the answer is complete. Nothing here logs the question, the answer or chunk text.
"""

import logging
from collections.abc import AsyncGenerator, Callable, Sequence
from contextlib import aclosing
from dataclasses import dataclass, field
from typing import Final

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.llm.base import (
    LlmClient,
    LlmError,
    LlmMessage,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTimeoutError,
    StreamStart,
    TextDelta,
    Usage,
)
from app.adapters.vectorstore.base import VectorStore
from app.core import guardrails
from app.core.chat_models import (
    ChatEvent,
    ChatRequest,
    CitationsEvent,
    DoneEvent,
    ErrorEvent,
    MetaEvent,
    TokenEvent,
)
from app.core.citations import build_citations
from app.core.context_budget import BudgetLimits, fit_context
from app.core.fallback import Language, error_message, not_found_message, refusal_message
from app.core.history import window
from app.core.injection import scan as scan_for_injection
from app.core.output_filter import OutputFilter, Verdict
from app.core.prompt_builder import PromptBuilder, new_canary
from app.core.retrieval import RetrievedChunk, retrieve
from app.core.rewrite import rewrite_question
from app.core.tokens import estimate_tokens

logger = logging.getLogger(__name__)

NO_MODEL: Final = "none"  # `meta.model` and `meta.templateVersion` when no LLM is involved


@dataclass(frozen=True, slots=True)
class ChatConfig:
    top_k: int = 6
    # Cosine similarity below which a chunk is not "relevant". A starting point for e5 vectors,
    # which sit in a narrow high band; the M7 evaluation measures the real value.
    score_threshold: float = 0.78
    limits: BudgetLimits = field(default_factory=BudgetLimits)
    temperature: float = 0.2


@dataclass(slots=True)
class _Turn:
    """What the turn has learned so far (the flags travel in `done`)."""

    language: Language
    flags: list[str] = field(default_factory=list)
    tokens_in: int = 0
    tokens_out: int = 0
    meta_sent: bool = False

    def flag(self, name: str) -> None:
        if name not in self.flags:
            self.flags.append(name)

    def done(self, *, fallback_used: bool = False) -> DoneEvent:
        return DoneEvent(self.tokens_in, self.tokens_out, fallback_used, tuple(self.flags))


class ChatOrchestrator:
    def __init__(
        self,
        *,
        embedder: EmbeddingModel,
        store: VectorStore,
        llm: LlmClient,
        prompts: PromptBuilder | None = None,
        config: ChatConfig | None = None,
        canary_factory: Callable[[], str] = new_canary,
    ) -> None:
        self._embedder = embedder
        self._store = store
        self._llm = llm
        self._prompts = prompts or PromptBuilder()
        self._config = config or ChatConfig()
        self._canary_factory = canary_factory

    async def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]:
        """The events of one turn. An unexpected failure becomes `error internal_error`: never a
        stack trace, never a half-open stream."""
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

    # ---- the turn -----------------------------------------------------------------------------

    async def _turn(self, request: ChatRequest, turn: _Turn) -> AsyncGenerator[ChatEvent, None]:
        for flag in guardrails.question_flags(request.question):
            turn.flag(flag)

        history = window(request.history.messages)
        rewrite = await rewrite_question(
            llm=self._llm, prompts=self._prompts, history=history, question=request.question
        )
        turn.tokens_in += rewrite.tokens_in or 0
        turn.tokens_out += rewrite.tokens_out or 0
        question = rewrite.question
        if rewrite.suspected:
            turn.flag(guardrails.REWRITE_INJECTION_SUSPECTED)

        retrieved = await retrieve(
            embedder=self._embedder,
            store=self._store,
            query=question,
            allowed_folder_ids=request.allowed_folder_ids,
            top_k=self._config.top_k,
            score_threshold=self._config.score_threshold,
        )
        if retrieved.rejected_hits:
            turn.flag(guardrails.RETRIEVAL_FILTER_VIOLATION)
        if not retrieved.chunks:
            async for event in self._not_found(turn):
                yield event
            return

        canary = self._canary_factory()
        limits = self._config.limits
        fallback_message = not_found_message(turn.language)
        memories = [memory.text for memory in request.memories]

        def system_text(kept_memories: Sequence[str]) -> str:
            return self._prompts.render_system(
                user=request.user,
                memories=kept_memories,
                canary=canary,
                fallback_message=fallback_message,
                field_chars=limits.user_field_chars,
            )

        fitted = fit_context(
            limits=limits,
            system_tokens=estimate_tokens(system_text([])),
            question_tokens=estimate_tokens(self._prompts.render_qa(chunks=[], question=question)),
            chunks=retrieved.chunks,
            history=history,
            memories=memories,
        )
        if fitted.trimmed:
            turn.flag(guardrails.CONTEXT_TRIMMED)
        if not fitted.chunks:
            async for event in self._not_found(turn):
                yield event
            return
        if any(_looks_injected(chunk) for chunk in fitted.chunks):
            turn.flag(guardrails.CHUNK_INJECTION_SUSPECTED)

        system = system_text(fitted.memories)
        messages = (
            *(LlmMessage(message.role, message.content) for message in fitted.history),
            LlmMessage("user", self._prompts.render_qa(chunks=fitted.chunks, question=question)),
        )
        llm_request = LlmRequest(
            task="answer",
            system=system,
            messages=messages,
            max_output_tokens=limits.answer,
            temperature=self._config.temperature,
        )
        # `aclosing`: closing this generator must close the model stream too, or a client that
        # leaves would leave the upstream call running.
        async with aclosing(self._answer(llm_request, fitted.chunks, canary, turn)) as events:
            async for event in events:
                yield event

    async def _not_found(self, turn: _Turn) -> AsyncGenerator[ChatEvent, None]:
        """No readable chunk is relevant: the fixed message, no LLM call (spec 5.1 step 10)."""
        turn.flag(guardrails.NO_RELEVANT_CHUNKS)
        yield MetaEvent(NO_MODEL, NO_MODEL)
        yield TokenEvent(not_found_message(turn.language))
        yield turn.done()

    async def _answer(
        self,
        request: LlmRequest,
        chunks: Sequence[RetrievedChunk],
        canary: str,
        turn: _Turn,
    ) -> AsyncGenerator[ChatEvent, None]:
        model = self._llm.model_for("answer")
        fallback_used = False
        usage: Usage | None = None
        raw_characters = 0
        streamed = False
        meta_sent = False
        output_filter = OutputFilter(canary=canary, valid_citations={chunk.n for chunk in chunks})
        version = self._prompts.system_version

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
                            yield MetaEvent(model, version)
                        raw_characters += len(event.text)
                        settled = output_filter.feed(event.text)
                        if output_filter.leaked:
                            break  # leaving the block closes the upstream call
                        if settled:
                            streamed = True
                            yield TokenEvent(settled)
        except LlmSafetyBlockedError:
            turn.flag(guardrails.LLM_SAFETY_BLOCKED)
            if not meta_sent:
                yield MetaEvent(model, version)
            if streamed:
                yield self._error("answer_blocked", turn)
                return
            yield TokenEvent(refusal_message(turn.language))
            self._count_tokens(turn, request, usage, raw_characters)
            yield turn.done(fallback_used=fallback_used)
            return
        except LlmError as error:
            if not meta_sent:
                yield MetaEvent(model, version)
            code = "llm_timeout" if isinstance(error, LlmTimeoutError) else "llm_unavailable"
            yield self._error(code, turn)
            return

        if not meta_sent:
            yield MetaEvent(model, version)
        tail = output_filter.finish()
        if output_filter.verdict is Verdict.CANARY_LEAKED:
            turn.flag(guardrails.CANARY_LEAKED)
            yield self._error("canary_leaked", turn)
            return
        if output_filter.verdict is Verdict.NO_CITATION:
            turn.flag(guardrails.ANSWER_BLOCKED)
            yield self._error("answer_blocked", turn)
            return

        if tail:
            yield TokenEvent(tail)
        if output_filter.sanitized:
            turn.flag(guardrails.OUTPUT_SANITIZED)
        if not output_filter.cited:
            turn.flag(guardrails.MODEL_SAID_NOT_FOUND)
        if usage is not None and usage.truncated:
            turn.flag(guardrails.ANSWER_TRUNCATED)
        self._count_tokens(turn, request, usage, raw_characters)
        yield CitationsEvent(tuple(build_citations(output_filter.cited, chunks)))
        yield turn.done(fallback_used=fallback_used)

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
