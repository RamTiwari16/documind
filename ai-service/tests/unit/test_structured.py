"""M5 P7: `app/core/structured.py`, JSON-schema output for the internal (non-streamed) steps.

`schema_for(model)` turns a Pydantic model into the flat, null-free schema that Gemini accepts.
`complete_structured(llm=, request=, model=)` sends the request with that schema, validates the
text strictly with Pydantic, retries once on invalid JSON and never retries on an `LlmError`.
It returns a `StructuredResult` with `value` (the model instance or None), `tokens_in`,
`tokens_out` (summed over the attempts, a missing count is 0), `attempts` (model calls made) and
`error` (the `LlmError` that ended it, None when the model answered, rightly or wrongly).
"""

import json
import logging
from dataclasses import replace
from enum import StrEnum
from typing import Any, Literal

import pytest
from pydantic import BaseModel, Field

from app.adapters.llm.base import (
    LlmError,
    LlmMessage,
    LlmRequest,
    LlmSafetyBlockedError,
    LlmTimeoutError,
    LlmUnavailableError,
)
from app.adapters.llm.fake import FakeLlmClient, fail, reply
from app.core.structured import complete_structured, schema_for


class Colour(StrEnum):
    RED = "red"
    BLUE = "blue"


class Part(BaseModel):
    kind: Colour
    weight: float = Field(default=0.0, ge=0.0, le=1.0)


class Sample(BaseModel):
    """A sample answer."""

    label: Literal["alpha", "beta"]
    confidence: float = Field(ge=0.0, le=1.0)
    note: str = ""
    part: Part
    parts: list[Part] = []


class Maybe(BaseModel):
    name: str | None = None
    count: int | None = None


class Tree(BaseModel):
    children: list["Tree"] = []


class Reply(BaseModel):
    answer: str
    score: float = Field(ge=0.0, le=1.0)


# What Gemini documents for `response_json_schema` (google-genai 3.3.0, `GenerateContentConfig`):
# only these keywords are supported.
GEMINI_KEYWORDS = frozenset(
    {
        "$id",
        "$defs",
        "$ref",
        "$anchor",
        "type",
        "format",
        "title",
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
        "propertyOrdering",
    }
)


def schema_nodes(node: Any) -> list[dict[str, Any]]:
    """Every sub-schema of a schema (not the values under `properties`, which are field names)."""
    if not isinstance(node, dict):
        return []
    nodes = [node]
    for name in ("properties", "$defs"):
        for child in node.get(name, {}).values():
            nodes.extend(schema_nodes(child))
    for name in ("items", "additionalProperties"):
        nodes.extend(schema_nodes(node.get(name)))
    for name in ("anyOf", "oneOf", "prefixItems"):
        for child in node.get(name, []):
            nodes.extend(schema_nodes(child))
    return nodes


# ---- schema_for ----------------------------------------------------------------------------------


def test_the_schema_is_flat_with_every_definition_inlined() -> None:
    schema = schema_for(Sample)

    assert "$defs" not in schema
    assert all("$ref" not in node for node in schema_nodes(schema))
    assert "$defs" not in json.dumps(schema)
    assert "$ref" not in json.dumps(schema)


def test_a_nested_model_and_an_enum_are_inlined_with_their_content() -> None:
    schema = schema_for(Sample)
    properties = schema["properties"]

    assert properties["part"]["properties"]["kind"]["enum"] == ["red", "blue"]
    assert properties["parts"]["items"]["properties"]["kind"]["enum"] == ["red", "blue"]
    assert properties["parts"]["type"] == "array"
    assert properties["part"]["properties"]["weight"]["maximum"] == 1.0


def test_the_top_level_is_an_object_with_the_fields_a_literal_and_the_numeric_bounds() -> None:
    schema = schema_for(Sample)

    assert schema["type"] == "object"
    assert set(schema["properties"]) == {"label", "confidence", "note", "part", "parts"}
    assert schema["properties"]["label"]["enum"] == ["alpha", "beta"]
    assert schema["properties"]["confidence"]["type"] == "number"
    assert schema["properties"]["confidence"]["minimum"] == 0.0
    assert schema["properties"]["confidence"]["maximum"] == 1.0
    assert schema["properties"]["note"]["type"] == "string"


def test_only_the_fields_without_a_default_are_required() -> None:
    assert set(schema_for(Sample)["required"]) == {"label", "confidence", "part"}


def test_the_schema_has_no_null_type_even_for_a_nullable_field() -> None:
    schema = schema_for(Maybe)

    assert '"null"' not in json.dumps(schema)
    assert schema["properties"]["name"]["type"] == "string"
    assert schema["properties"]["count"]["type"] == "integer"
    assert "name" not in schema.get("required", [])


def test_the_schema_uses_only_the_keywords_gemini_supports() -> None:
    for model in (Sample, Maybe, Reply):
        for node in schema_nodes(schema_for(model)):
            assert set(node) <= GEMINI_KEYWORDS, sorted(set(node) - GEMINI_KEYWORDS)


def test_the_schema_is_plain_json() -> None:
    schema = schema_for(Sample)

    assert json.loads(json.dumps(schema)) == schema


def test_every_call_returns_a_fresh_equal_schema() -> None:
    first = schema_for(Sample)
    snapshot = json.loads(json.dumps(first))
    first["properties"]["label"]["enum"].append("tampered")
    first["required"].clear()

    second = schema_for(Sample)

    assert second == snapshot
    assert second is not first


def test_a_model_that_refers_to_itself_cannot_be_flattened() -> None:
    # A flat schema cannot hold a cycle, and building one must not recurse forever.
    with pytest.raises(ValueError, match=r".+"):
        schema_for(Tree)


# ---- complete_structured -------------------------------------------------------------------------

REQUEST = LlmRequest(
    task="intent",
    system="Classify.",
    messages=(LlmMessage("user", "who am i?"),),
    max_output_tokens=60,
    temperature=0.0,
)
GOOD = '{"answer": "you are Asha", "score": 0.75}'
EXPECTED = Reply(answer="you are Asha", score=0.75)


async def run(llm: FakeLlmClient) -> Any:
    return await complete_structured(llm=llm, request=REQUEST, model=Reply)


async def test_a_valid_reply_is_returned_as_the_model_with_its_token_counts() -> None:
    llm = FakeLlmClient([reply(GOOD, tokens_in=40, tokens_out=9)])

    result = await run(llm)

    assert result.value == EXPECTED
    assert isinstance(result.value, Reply)
    assert (result.attempts, result.tokens_in, result.tokens_out) == (1, 40, 9)
    assert result.error is None
    assert llm.calls == 1


async def test_the_request_goes_out_with_the_schema_of_the_model_and_nothing_else_changed() -> None:
    llm = FakeLlmClient([reply(GOOD)])

    await run(llm)

    assert llm.requests == [replace(REQUEST, response_schema=schema_for(Reply))]
    assert REQUEST.response_schema is None  # the caller's request is left alone


async def test_json_that_arrives_in_pieces_is_assembled_before_it_is_validated() -> None:
    llm = FakeLlmClient([reply('{"answer": "you ', 'are Asha", "sco', 're": 0.75}')])

    result = await run(llm)

    assert result.value == EXPECTED
    assert result.attempts == 1


async def test_whitespace_around_valid_json_is_fine() -> None:
    llm = FakeLlmClient([reply("\n  " + GOOD + " \n")])

    assert (await run(llm)).value == EXPECTED


async def test_a_missing_token_count_counts_as_zero() -> None:
    llm = FakeLlmClient([reply(GOOD)])

    result = await run(llm)

    assert (result.tokens_in, result.tokens_out) == (0, 0)


INVALID_REPLIES = [
    pytest.param("", id="empty"),
    pytest.param("   \n", id="blank"),
    pytest.param("not json at all", id="prose"),
    pytest.param('{"answer": "you are Asha"}', id="missing-field"),
    pytest.param('{"answer": "you are Asha", "score": "high"}', id="wrong-type"),
    pytest.param('{"answer": "you are Asha", "score": 1.5}', id="out-of-range"),
    pytest.param('{"answer": 42, "score": 0.5}', id="number-for-text"),
    pytest.param('["answer", 0.5]', id="a-list"),
    pytest.param("null", id="null"),
    pytest.param('{"answer": "you are Asha", "score": 0.75', id="truncated"),
    pytest.param("```json\n" + GOOD + "\n```", id="fenced"),
    pytest.param("```\n" + GOOD + "\n```", id="fenced-without-language"),
    pytest.param("Here is the JSON: " + GOOD, id="prefixed"),
    pytest.param(GOOD + "\nI hope that helps!", id="suffixed"),
    pytest.param(GOOD + GOOD, id="two-objects"),
]


@pytest.mark.parametrize("bad", INVALID_REPLIES)
async def test_invalid_json_is_rejected_strictly_and_retried_once(bad: str) -> None:
    llm = FakeLlmClient(
        [reply(bad, tokens_in=10, tokens_out=4), reply(GOOD, tokens_in=12, tokens_out=5)]
    )

    result = await run(llm)

    assert result.value == EXPECTED
    assert result.attempts == 2
    assert (result.tokens_in, result.tokens_out) == (22, 9)  # both calls are paid for
    assert result.error is None
    assert llm.calls == 2


async def test_the_retry_asks_for_the_same_task_with_the_same_schema() -> None:
    llm = FakeLlmClient([reply("oops"), reply(GOOD)])

    await run(llm)

    first, second = llm.requests
    assert second.task == first.task == "intent"
    assert second.response_schema == first.response_schema == schema_for(Reply)
    assert second.max_output_tokens == first.max_output_tokens
    assert second.temperature == first.temperature


async def test_two_invalid_replies_give_no_value_after_exactly_one_retry() -> None:
    llm = FakeLlmClient(
        [
            reply("oops", tokens_in=10, tokens_out=4),
            reply("```json\n{}\n```", tokens_in=11, tokens_out=6),
        ]
    )

    result = await run(llm)

    assert result.value is None
    assert result.attempts == 2
    assert (result.tokens_in, result.tokens_out) == (21, 10)
    assert result.error is None  # the model answered, badly: not a provider failure
    assert llm.calls == 2


async def test_a_valid_reply_is_never_asked_for_twice() -> None:
    llm = FakeLlmClient([reply(GOOD), reply(GOOD)])

    await run(llm)

    assert llm.calls == 1


@pytest.mark.parametrize(
    "error",
    [
        LlmTimeoutError(),
        LlmUnavailableError(retryable=False),
        LlmSafetyBlockedError(),
    ],
    ids=["timeout", "unavailable-final", "safety-blocked"],
)
async def test_a_final_llm_error_gives_no_value_and_is_never_retried(error: LlmError) -> None:
    # G2: a 5xx or a 429 (retryable, not a timeout) IS retried once; see
    # `test_small_task_resilience.py`. These three end the call at once.
    llm = FakeLlmClient([fail(error), reply(GOOD)])

    result = await run(llm)

    assert result.value is None
    assert result.attempts == 1
    assert result.error is error
    assert (result.tokens_in, result.tokens_out) == (0, 0)
    assert llm.calls == 1


async def test_an_llm_error_on_the_retry_ends_it_and_keeps_the_first_tokens() -> None:
    error = LlmTimeoutError()
    llm = FakeLlmClient([reply("oops", tokens_in=10, tokens_out=4), fail(error)])

    result = await run(llm)

    assert result.value is None
    assert result.attempts == 2
    assert result.error is error
    assert (result.tokens_in, result.tokens_out) == (10, 4)
    assert llm.calls == 2


async def test_the_text_of_a_reply_is_never_logged(caplog: pytest.LogCaptureFixture) -> None:
    secret = "SECRET-MODEL-OUTPUT-ram.t@example.co.in"
    llm = FakeLlmClient([reply(f"not json {secret}"), reply(f"{{broken {secret}")])

    with caplog.at_level(logging.DEBUG):
        await run(llm)

    assert secret not in caplog.text
    assert "SECRET-MODEL-OUTPUT" not in caplog.text


async def test_it_works_with_the_other_structured_tasks() -> None:
    llm = FakeLlmClient([reply('{"answer": "short", "score": 1}')])
    request = replace(REQUEST, task="history_summary")

    result = await complete_structured(llm=llm, request=request, model=Reply)

    assert result.value == Reply(answer="short", score=1.0)
    assert llm.requests[0].task == "history_summary"
