"""JSON-schema output for the internal steps (spec component 12: response formatting).

The classifier, the follow-up rewrite and the history summary ask the model for JSON. Each step
defines a Pydantic model; `schema_for` turns it into the schema the provider is given, and
`complete_structured` sends the request, validates the reply against the model and asks once more
when the reply is not valid. The model's text is data, never a decision: a reply that stays invalid
gives no value and the caller falls back to its default.

These steps are optional work, so they are cheap and bounded in TIME, not only in calls:

* an invalid or truncated reply is asked for once more (`MAX_ATTEMPTS` = one try and one retry);
* a transient provider error (retryable, and not a timeout: a 5xx or a 429) is retried once after a
  short pause (`TRANSIENT_RETRY_DELAY_SECONDS`), but only while MORE THAN HALF of the deadline is
  still left (`retry_until_for`): a retry that has no time to finish only delays the turn. A
  timeout, a safety block or a rejected key is not retried;
* all of it happens inside ONE deadline (`deadline_seconds`, the small-model timeout). One step can
  therefore make up to three calls (invalid reply, then a transient error, then a good reply), but
  never takes longer than the deadline, which is what keeps the worst silence before the first
  event where `Settings.worst_case_first_token_seconds` says.

Nothing here logs a reply (it may quote the user's words).
"""

import asyncio
from dataclasses import dataclass, replace
from typing import Any, Final

from pydantic import BaseModel, ValidationError

from app.adapters.llm.base import LlmClient, LlmCompletion, LlmError, LlmRequest, LlmTimeoutError

# One try and one retry: a second invalid reply is not worth a third paid call.
MAX_ATTEMPTS: Final = 2
# The pause before the one retry of a transient provider error.
TRANSIENT_RETRY_DELAY_SECONDS: Final = 1.0

# The JSON-schema keywords Gemini accepts in `response_json_schema` (google-genai 3.3.0). Anything
# else Pydantic writes (`default`, `title`, `maxLength`, `const`, ...) is left out of what the model
# is sent; Pydantic still enforces it when the reply is validated.
_KEYWORDS: Final = frozenset(
    {
        "type",
        "format",
        "description",
        "enum",
        "items",
        "prefixItems",
        "minItems",
        "maxItems",
        "minimum",
        "maximum",
        "anyOf",
        "oneOf",
        "properties",
        "additionalProperties",
        "required",
    }
)
_SCHEMA_LISTS: Final = frozenset({"anyOf", "oneOf", "prefixItems"})
_SCHEMA_VALUES: Final = frozenset({"items", "additionalProperties"})


def schema_for(model: type[BaseModel]) -> dict[str, Any]:
    """The JSON schema of `model` in the subset providers accept: one self-contained object (every
    `$ref` inlined, so no `$defs`), no `null` type (an optional field is simply not `required`) and
    only the keywords in `_KEYWORDS`. Returns fresh objects on every call. Raises `ValueError` for a
    model that contains itself: a flat schema cannot hold a cycle."""
    raw = model.model_json_schema()
    return _flatten(raw, raw.get("$defs", {}), ())


def _flatten(
    node: dict[str, Any], definitions: dict[str, Any], active: tuple[str, ...]
) -> dict[str, Any]:
    node = _without_null_option(node)  # first: `Part | None` leaves a bare `$ref` to resolve
    if "$ref" in node:
        name = str(node["$ref"]).rsplit("/", 1)[-1]
        if name in active:
            raise ValueError(f"the schema of {name} refers to itself and cannot be flattened")
        siblings = {key: value for key, value in node.items() if key != "$ref"}
        return _flatten({**definitions[name], **siblings}, definitions, (*active, name))

    flat: dict[str, Any] = {}
    for key, value in node.items():
        if key == "properties":
            flat[key] = {name: _flatten(sub, definitions, active) for name, sub in value.items()}
        elif key not in _KEYWORDS:
            continue
        elif key in _SCHEMA_LISTS:
            flat[key] = [_flatten(option, definitions, active) for option in value]
        elif key in _SCHEMA_VALUES and isinstance(value, dict):
            flat[key] = _flatten(value, definitions, active)
        elif isinstance(value, list):
            flat[key] = list(value)  # enum, required
        else:
            flat[key] = value
    return flat


def _without_null_option(node: dict[str, Any]) -> dict[str, Any]:
    """`X | None` is `anyOf: [X, {type: null}]`; Gemini has no null type, so it becomes `X` (the
    field is not in `required` anyway, because it has a default)."""
    for key in ("anyOf", "oneOf"):
        options = node.get(key)
        if not options:
            continue
        kept = [option for option in options if option.get("type") != "null"]
        if len(kept) == len(options):
            continue
        rest = {name: value for name, value in node.items() if name != key}
        if len(kept) == 1:
            return {**rest, **kept[0]}
        return {**rest, key: kept}
    return node


def retry_until_for(deadline_seconds: float | None) -> float | None:
    """The event-loop time after which a transient error is no longer retried: half of the
    deadline from now. None when there is no deadline."""
    if deadline_seconds is None:
        return None
    return asyncio.get_running_loop().time() + deadline_seconds / 2


def deadline_at_for(deadline_seconds: float | None) -> float | None:
    """The event-loop time at which the caller's deadline ends (None when there is none). Each call
    is told when it ends (`LlmRequest.deadline_at`), so a provider that only hangs is
    ended by the resilient client, and counted by its breaker, before the caller cancels it."""
    if deadline_seconds is None:
        return None
    return asyncio.get_running_loop().time() + deadline_seconds


def is_transient(error: LlmError) -> bool:
    """A 5xx or a 429 that another try may fix. A timeout is not (the step has used its time), a
    safety block and a rejected key are not (the same call would fail the same way)."""
    return error.retryable and not isinstance(error, LlmTimeoutError)


async def complete_with_transient_retry(
    llm: LlmClient,
    request: LlmRequest,
    *,
    retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS,
    retry_until: float | None = None,
    deadline_at: float | None = None,
    on_call: Any = None,
) -> LlmCompletion:
    """`llm.complete(request)`, and once more after `retry_delay_seconds` if the first call failed
    with a transient error before the event-loop time `retry_until` (None: always). The error of the
    second call is raised as it is. `on_call` (optional) is called with no arguments before each
    call, for counting. With `deadline_at` (see `deadline_at_for`) each call is told when the
    caller's deadline ends."""
    for retry in (False, True):
        if on_call is not None:
            on_call()
        if deadline_at is not None:
            request = replace(request, deadline_at=deadline_at)
        try:
            return await llm.complete(request)
        except LlmError as error:
            if retry or not is_transient(error):
                raise
            if retry_until is not None and asyncio.get_running_loop().time() >= retry_until:
                raise
            await asyncio.sleep(retry_delay_seconds)
    raise AssertionError("unreachable")  # pragma: no cover


@dataclass(frozen=True, slots=True)
class StructuredResult[T: BaseModel]:
    """What `complete_structured` learned.

    `value` is the validated reply, or `None` when there is none. `error` is the provider failure
    that ended it (a second transient error, a timeout, the deadline), `None` when the model
    answered, rightly or not. Token counts add up over every call made (a count the provider did
    not report is 0); `attempts` is how many calls were made."""

    value: T | None
    tokens_in: int
    tokens_out: int
    attempts: int
    error: LlmError | None = None


async def complete_structured[T: BaseModel](
    *,
    llm: LlmClient,
    request: LlmRequest,
    model: type[T],
    deadline_seconds: float | None = None,
    retry_delay_seconds: float = TRANSIENT_RETRY_DELAY_SECONDS,
    schema: dict[str, Any] | None = None,
) -> StructuredResult[T]:
    """Asks for JSON in the schema of `model` and validates the reply strictly (no coercion, no
    code fences, nothing before or after the JSON). An invalid or truncated reply is asked for once
    more with the same request; a transient provider error is retried once; any other provider
    error ends the call at once. Everything is inside `deadline_seconds` (None: no deadline).

    `schema` replaces the schema derived from `model` when the caller narrows it per request (the
    tool choice puts the OFFERED tools in an enum); the reply is still validated against `model`."""
    asked = replace(request, response_schema=schema if schema is not None else schema_for(model))
    tally = _Tally()
    retry_until = retry_until_for(deadline_seconds)
    deadline_at = deadline_at_for(deadline_seconds)
    try:
        async with asyncio.timeout(deadline_seconds):
            value = await _attempts(
                llm, asked, model, tally, retry_delay_seconds, retry_until, deadline_at
            )
    except LlmError as error:
        return StructuredResult(None, tally.tokens_in, tally.tokens_out, tally.calls, error)
    except TimeoutError:
        return StructuredResult(
            None, tally.tokens_in, tally.tokens_out, tally.calls, LlmTimeoutError()
        )
    return StructuredResult(value, tally.tokens_in, tally.tokens_out, tally.calls)


@dataclass(slots=True)
class _Tally:
    calls: int = 0
    tokens_in: int = 0
    tokens_out: int = 0

    def call(self) -> None:
        self.calls += 1


async def _attempts[T: BaseModel](
    llm: LlmClient,
    asked: LlmRequest,
    model: type[T],
    tally: _Tally,
    retry_delay_seconds: float,
    retry_until: float | None,
    deadline_at: float | None,
) -> T | None:
    for _ in range(MAX_ATTEMPTS):
        completion = await complete_with_transient_retry(
            llm,
            asked,
            retry_delay_seconds=retry_delay_seconds,
            retry_until=retry_until,
            deadline_at=deadline_at,
            on_call=tally.call,
        )
        tally.tokens_in += completion.tokens_in or 0
        tally.tokens_out += completion.tokens_out or 0
        if completion.truncated:
            continue  # cut at the output limit: whatever it parses to is not the whole answer
        try:
            return model.model_validate_json(completion.text, strict=True)
        except ValidationError:
            continue
    return None
