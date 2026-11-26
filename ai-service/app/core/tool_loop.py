"""The tool loop (spec 5.2, component 9, docs/plan/M6.md decisions 1, 2, 5): the small model picks a
tool, Python validates the pick, .NET runs it, and the loop repeats at most three times.

One iteration is one small-model "tool choice" call (JSON-schema output, `tool_choice` task) and at
most one tool call. The reply is data, never a decision about access:

* The schema's `tool` enum is built from the OFFERED tools only, and the reply is validated again
  here: a tool that was not offered, a second tool, an unknown or extra field, a malformed id or a
  too long text is refused and nothing is sent (flag `tool_args_invalid`). Nothing the model wrote
  is used as a URL, a header or a command: the executor maps a tool NAME to a fixed path.
* A choice call that fails or is unusable on the first iteration means no tool (flag
  `tool_choice_defaulted`): the turn goes the M5 way. After a tool succeeded it ends the loop and
  the answer uses what was gathered.
* A call that comes back denied, failed, invalid, limited or late ends the loop. A `tool` event
  (`running`, then `ok`, `denied` or `error`) is sent before and after each call, so the relay never
  waits long in silence.
* `tool_limit_reached` means exactly this: the iteration cap was reached, i.e. the third call
  (the configured maximum) ran and succeeded, so the loop stopped WITHOUT asking the model again.
  It does not mean the model wanted a fourth call: that cannot be known without one more paid
  model call, which the loop does not make. A three-step chain that was complete is flagged too.
  It is also set when .NET answers 429 (more calls than one token may make).
* The context token is passed to the executor and nowhere else: it is not in a prompt, an event, a
  log line or an error. The loop logs only a tool name and an exception type.

The caller (`services/tool_turn.py`) decides what the outcome means for the turn.
"""

import asyncio
import logging
from collections.abc import AsyncGenerator, Mapping, Sequence
from dataclasses import dataclass, field
from typing import Any, Final, Literal

from pydantic import BaseModel, ConfigDict, Field
from pydantic.alias_generators import to_camel

from app.adapters.llm.base import LlmClient, LlmMessage, LlmRequest
from app.adapters.tools.base import ToolExecutor, ToolOutcome, ToolStatus
from app.core import guardrails
from app.core.chat_models import HistoryMessage, ToolEvent, ToolEventStatus
from app.core.prompt_builder import PromptBuilder
from app.core.structured import TRANSIENT_RETRY_DELAY_SECONDS, complete_structured, schema_for
from app.core.tools import (
    TOOL_DEFINITIONS,
    ToolArgumentError,
    ToolResultError,
    format_result,
    is_guid,
    validate_arguments,
)

logger = logging.getLogger(__name__)

MAX_ITERATIONS: Final = 3  # spec 5.2
TOOL_CHOICE_MAX_OUTPUT_TOKENS: Final = 1_024  # a short JSON object and room for a model that thinks
RECENT_MESSAGES: Final = (
    2  # how many of the last messages the choice is shown (as in the classifier)
)

_EVENT_STATUS: Final[Mapping[ToolStatus, ToolEventStatus]] = {
    "ok": "ok",
    "unauthorized": "denied",
    "denied": "denied",
    "invalid": "error",
    "rate_limited": "error",
    "timeout": "error",
    "error": "error",
}
_FAILURE_FLAG: Final[Mapping[ToolStatus, str]] = {
    "unauthorized": guardrails.TOOL_DENIED,
    "denied": guardrails.TOOL_DENIED,
    "invalid": guardrails.TOOL_ARGS_INVALID,
    "rate_limited": guardrails.TOOL_LIMIT_REACHED,
    "timeout": guardrails.TOOL_FAILED,
    "error": guardrails.TOOL_FAILED,
}


class ToolChoiceReply(BaseModel):
    """What the choice call must return. Optional text fields are empty strings, not null (Gemini's
    schema subset has no null). Fields the model adds that are not in this class are kept in
    `model_extra` and refused by `validate_arguments`, so a stray field is flagged, not ignored."""

    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True, extra="allow")

    action: Literal["tool", "answer"]
    tool: str = ""
    name_query: str = ""
    folder_id: str = ""
    document_id: str = ""
    date_from: str = Field(default="", alias="from")
    date_to: str = Field(default="", alias="to")

    def raw_arguments(self) -> dict[str, object]:
        """The arguments the model gave: the non-empty known ones and every unknown one."""
        known = {
            "nameQuery": self.name_query,
            "folderId": self.folder_id,
            "documentId": self.document_id,
            "from": self.date_from,
            "to": self.date_to,
        }
        arguments: dict[str, object] = {key: value for key, value in known.items() if value}
        arguments.update(self.model_extra or {})
        return arguments


_ARGUMENT_FIELDS: Final = ("nameQuery", "folderId", "documentId", "from", "to")


def choice_schema(offered: Sequence[str]) -> dict[str, Any]:
    """The JSON schema of one choice. The `tool` enum holds the OFFERED tools only, and only the
    arguments those tools take are listed, so a tool that is not offered is nowhere in it."""
    schema = schema_for(ToolChoiceReply)
    # The model class tolerates extra fields (to flag them); the model is not asked for any. The
    # class docstring is for developers, not for the model.
    schema.pop("additionalProperties", None)
    schema.pop("description", None)
    properties: dict[str, Any] = schema["properties"]
    properties["tool"]["enum"] = list(offered)
    used = {argument for name in offered for argument in TOOL_DEFINITIONS[name].arguments}
    for argument in _ARGUMENT_FIELDS:
        if argument not in used:
            properties.pop(argument, None)
    return schema


@dataclass(frozen=True, slots=True)
class ToolRecord:
    """One call of the loop and what became of it."""

    name: str
    outcome: ToolStatus
    event_status: ToolEventStatus
    text: str = ""  # the cleaned result as compact JSON (empty unless the call succeeded)
    data: dict[str, Any] = field(default_factory=dict)  # the same, as a value
    truncated: bool = False  # something was cut to its cap

    @property
    def line(self) -> str:
        """The line this call adds to a prompt (a fixed sentence for a failed call)."""
        if self.outcome == "ok":
            return f"{self.name}: {self.text}"
        return f"{self.name}: the call failed ({self.event_status})"


@dataclass(frozen=True, slots=True)
class LoopResult:
    """What the loop ended with (always the last item it yields)."""

    records: tuple[ToolRecord, ...]
    flags: tuple[str, ...]
    tokens_in: int
    tokens_out: int
    document_id: str | None = (
        None  # a `summarize_document` result that was found, ready, with an id
    )

    @property
    def used(self) -> bool:
        return any(record.outcome == "ok" for record in self.records)


class ToolLoop:
    def __init__(self, *, llm: LlmClient, prompts: PromptBuilder, executor: ToolExecutor) -> None:
        self._llm = llm
        self._prompts = prompts
        self._executor = executor

    async def run(
        self,
        *,
        question: str,
        recent: Sequence[HistoryMessage],
        offered: Sequence[str],
        context_token: str,
        correlation_id: str,
        max_iterations: int = MAX_ITERATIONS,
        tool_timeout_seconds: float = 10.0,
        choice_deadline_seconds: float | None = 10.0,
        retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS,
    ) -> AsyncGenerator[ToolEvent | LoopResult, None]:
        """Yields a `ToolEvent` before and after each call, then one `LoopResult`."""
        records: list[ToolRecord] = []
        flags: list[str] = []
        tokens_in = tokens_out = 0
        document_id: str | None = None
        schema = choice_schema(offered)
        context = list(recent)[-RECENT_MESSAGES:]

        def flag(name: str) -> None:
            if name not in flags:
                flags.append(name)

        limit = max(1, min(max_iterations, MAX_ITERATIONS))
        for iteration in range(limit):
            request = LlmRequest(
                task="tool_choice",
                messages=(
                    LlmMessage(
                        "user",
                        self._prompts.render_tool_choice(
                            question=question,
                            tools=offered,
                            results=[record.line for record in records],
                            recent=context,
                        ),
                    ),
                ),
                max_output_tokens=TOOL_CHOICE_MAX_OUTPUT_TOKENS,
                temperature=0.0,
            )
            choice = await complete_structured(
                llm=self._llm,
                request=request,
                model=ToolChoiceReply,
                deadline_seconds=choice_deadline_seconds,
                retry_delay_seconds=retry_delay_seconds,
                schema=schema,
            )
            tokens_in += choice.tokens_in
            tokens_out += choice.tokens_out
            reply = choice.value
            if reply is None:
                flag(guardrails.TOOL_CHOICE_DEFAULTED)
                break
            if reply.action == "answer":
                break
            if reply.tool not in offered:  # exact match: never a case or whitespace "fix"
                flag(guardrails.TOOL_ARGS_INVALID)
                break
            try:
                arguments = validate_arguments(reply.tool, reply.raw_arguments())
            except ToolArgumentError as error:
                logger.info("tool arguments refused: %s", error.reason)
                flag(guardrails.TOOL_ARGS_INVALID)
                break

            name = reply.tool
            yield ToolEvent(name, "running")
            outcome = await self._call(
                name, arguments, context_token, correlation_id, tool_timeout_seconds
            )
            record = _record(name, outcome)
            if record.truncated:
                flag(guardrails.TOOL_RESULT_TRUNCATED)
            yield ToolEvent(name, record.event_status)
            records.append(record)

            if record.outcome != "ok":
                flag(_FAILURE_FLAG[record.outcome])
                break
            flag(guardrails.TOOL_USED)
            found = record.data.get("documentId")
            if (
                name == "summarize_document"
                and record.data.get("found") is True
                and record.data.get("ready") is True
                and is_guid(found)
            ):
                document_id = str(found)
                break  # the document is read next: nothing more to ask a tool
            if iteration + 1 >= limit:
                flag(guardrails.TOOL_LIMIT_REACHED)  # the cap was reached: see the module docstring

        yield LoopResult(tuple(records), tuple(flags), tokens_in, tokens_out, document_id)

    async def _call(
        self,
        name: str,
        arguments: Mapping[str, str],
        context_token: str,
        correlation_id: str,
        timeout_seconds: float,
    ) -> ToolOutcome:
        try:
            async with asyncio.timeout(timeout_seconds):
                return await self._executor.execute(
                    name=name,
                    arguments=arguments,
                    context_token=context_token,
                    correlation_id=correlation_id,
                )
        except TimeoutError:
            logger.warning("tool %s: no answer within %.1f s", name, timeout_seconds)
            return ToolOutcome("timeout")
        except Exception as exc:
            # Only the type: the text of an exception can quote a header, an argument or a result.
            logger.warning("tool %s failed: %s", name, type(exc).__name__)
            return ToolOutcome("error")


def _record(name: str, outcome: ToolOutcome) -> ToolRecord:
    if outcome.status != "ok":
        return ToolRecord(name, outcome.status, _EVENT_STATUS[outcome.status])
    try:
        formatted = format_result(name, outcome.result)
    except ToolResultError:
        logger.warning("tool %s: the result is not the contract", name)
        return ToolRecord(name, "error", "error")
    return ToolRecord(name, "ok", "ok", formatted.text, formatted.data, formatted.truncated)
