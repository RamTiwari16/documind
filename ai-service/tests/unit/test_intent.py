"""Intent classification (P1, spec component 10): routing, validation, retry once, defaults.

The classifier is the small model with a JSON schema. Its output is validated with Pydantic:
invalid JSON gets one retry and then the default `document_question` (flag `intent_defaulted`);
an LLM error gets the default at once (no retry); a confidence below the minimum gets
`document_question` (flag `intent_low_confidence`); an unknown label is invalid.
"""

import pytest

from app.adapters.llm.base import (
    LlmSafetyBlockedError,
    LlmTimeoutError,
    LlmUnavailableError,
)
from app.adapters.llm.fake import FakeLlmClient, fail, reply
from app.core.intent import (
    INTENT_MAX_OUTPUT_TOKENS,
    INTENTS,
    Handler,
    classify_intent,
    route,
)
from app.core.prompt_builder import PromptBuilder
from tests.chat_helpers import intent_json

QUESTION = "What is the leave policy?"

EXPECTED_ROUTES = {
    "document_question": Handler.RAG_QA,
    "document_summary": Handler.RAG_SUMMARY,
    "file_lookup": Handler.RAG_LOOKUP,
    "identity": Handler.DIRECT,
    "app_help": Handler.DIRECT,
    "small_talk": Handler.DIRECT,
    "admin_query": Handler.DIRECT,
    "memory_update": Handler.MEMORY,
    "out_of_scope": Handler.REFUSE,
}


async def classify(llm: FakeLlmClient, question: str = QUESTION, **options: float):  # type: ignore[no-untyped-def]
    return await classify_intent(llm=llm, prompts=PromptBuilder(), question=question, **options)


# ---- the labels and where each one goes --------------------------------------------------------


def test_there_are_exactly_the_nine_labels_of_the_spec() -> None:
    assert set(INTENTS) == set(EXPECTED_ROUTES)
    assert len(INTENTS) == len(set(INTENTS)) == 9


def test_the_handlers_are_the_six_ways_a_turn_can_go() -> None:
    assert {handler.name for handler in Handler} == {
        "RAG_QA",
        "RAG_LOOKUP",
        "RAG_SUMMARY",
        "DIRECT",
        "MEMORY",
        "REFUSE",
    }


@pytest.mark.parametrize(("label", "handler"), sorted(EXPECTED_ROUTES.items()))
def test_each_label_routes_to_its_handler(label: str, handler: Handler) -> None:
    assert route(label) is handler


@pytest.mark.parametrize("label", ["", "delete_everything", "DOCUMENT_QUESTION", "document"])
def test_an_unknown_label_is_never_routed_anywhere(label: str) -> None:
    with pytest.raises((KeyError, ValueError)):
        route(label)


# ---- a valid answer ----------------------------------------------------------------------------


@pytest.mark.parametrize("label", sorted(EXPECTED_ROUTES))
async def test_a_valid_label_is_returned_as_the_classifier_gave_it(label: str) -> None:
    llm = FakeLlmClient([reply(intent_json(label, confidence=0.93))])

    outcome = await classify(llm)

    assert outcome.intent == label
    assert outcome.confidence == pytest.approx(0.93)
    assert outcome.flag is None
    assert llm.calls == 1


async def test_the_memory_and_folder_fields_are_carried_through() -> None:
    llm = FakeLlmClient(
        [reply(intent_json("memory_update", memory="I prefer short answers", folder="HR"))]
    )

    outcome = await classify(llm, "Remember that I prefer short answers")

    assert (outcome.memory, outcome.folder) == ("I prefer short answers", "HR")


async def test_the_optional_fields_may_be_left_out() -> None:
    llm = FakeLlmClient([reply('{"intent": "identity", "confidence": 0.9}')])

    outcome = await classify(llm, "Who am I?")

    assert (outcome.intent, outcome.memory, outcome.folder, outcome.flag) == (
        "identity",
        "",
        "",
        None,
    )


async def test_token_counts_of_the_classifier_call_are_reported() -> None:
    llm = FakeLlmClient([reply(intent_json(), tokens_in=31, tokens_out=9)])

    outcome = await classify(llm)

    assert (outcome.tokens_in, outcome.tokens_out) == (31, 9)


# ---- what is sent to the model ------------------------------------------------------------------


async def test_the_request_is_a_small_json_call_on_the_users_own_words() -> None:
    llm = FakeLlmClient([reply(intent_json())])

    await classify(llm, "Which file has the travel policy?")

    [request] = llm.requests
    assert request.task == "intent"
    assert request.temperature == 0.0
    assert request.max_output_tokens == INTENT_MAX_OUTPUT_TOKENS
    assert "Which file has the travel policy?" in "\n".join(m.content for m in request.messages)


async def test_the_request_carries_a_json_schema_with_the_four_fields_and_the_nine_labels() -> None:
    llm = FakeLlmClient([reply(intent_json())])

    await classify(llm)

    schema = llm.requests[0].response_schema
    assert schema is not None
    properties = schema["properties"]
    assert set(properties) == {"intent", "confidence", "memory", "folder"}
    assert set(properties["intent"]["enum"]) == set(INTENTS)


async def test_the_classifier_prompt_names_every_label() -> None:
    llm = FakeLlmClient([reply(intent_json())])

    await classify(llm)

    sent = "\n".join(m.content for m in llm.requests[0].messages) + llm.requests[0].system
    for label in INTENTS:
        assert label in sent


# ---- invalid output: one retry, then the default -----------------------------------------------

INVALID_REPLIES = [
    "",
    "not json at all",
    '{"intent": "identity", "confidence": ',  # cut off
    "[]",
    "null",
    "42",
    '"identity"',
    "{}",
    '{"confidence": 0.9}',  # no label
    '{"intent": "delete_everything", "confidence": 0.9}',  # an unknown label is invalid
    '{"intent": 7, "confidence": 0.9}',
    '{"intent": null, "confidence": 0.9}',
    '{"intent": "identity", "confidence": 1.5}',  # outside 0..1
    '{"intent": "identity", "confidence": -0.1}',
    '{"intent": "identity", "confidence": "high"}',
    '{"intent": "identity", "confidence": 0.9, "memory": 5}',
]


@pytest.mark.parametrize("invalid", INVALID_REPLIES)
async def test_an_invalid_reply_is_retried_once_and_the_second_answer_is_used(
    invalid: str,
) -> None:
    llm = FakeLlmClient([reply(invalid), reply(intent_json("app_help"))])

    outcome = await classify(llm)

    assert llm.calls == 2
    assert (outcome.intent, outcome.flag) == ("app_help", None)


@pytest.mark.parametrize("invalid", INVALID_REPLIES)
async def test_two_invalid_replies_give_the_default_after_exactly_one_retry(invalid: str) -> None:
    llm = FakeLlmClient([reply(invalid), reply(invalid), reply(intent_json("identity"))])

    outcome = await classify(llm)

    assert llm.calls == 2  # the third scripted answer is never asked for
    assert (outcome.intent, outcome.flag) == ("document_question", "intent_defaulted")
    assert (outcome.memory, outcome.folder) == ("", "")


async def test_every_attempt_asks_for_the_schema() -> None:
    llm = FakeLlmClient([reply("nope"), reply("still nope")])

    await classify(llm)

    assert [request.task for request in llm.requests] == ["intent", "intent"]
    assert all(request.response_schema is not None for request in llm.requests)


# ---- an LLM error: the default at once, no retry ------------------------------------------------


@pytest.mark.parametrize(
    "error",
    [
        LlmUnavailableError(retryable=False),
        LlmTimeoutError(),
        LlmSafetyBlockedError(),
    ],
)
async def test_a_final_llm_error_gives_the_default_without_a_retry(error: Exception) -> None:
    # G2: a transient error (5xx, 429) is retried once: see `test_small_task_resilience.py`.
    llm = FakeLlmClient([fail(error), reply(intent_json("identity"))])  # type: ignore[arg-type]

    outcome = await classify(llm)

    assert llm.calls == 1
    assert (outcome.intent, outcome.flag) == ("document_question", "intent_defaulted")
    assert (outcome.memory, outcome.folder) == ("", "")


async def test_an_error_on_the_retry_also_gives_the_default() -> None:
    llm = FakeLlmClient([reply("not json"), fail(LlmTimeoutError())])

    outcome = await classify(llm)

    assert llm.calls == 2
    assert (outcome.intent, outcome.flag) == ("document_question", "intent_defaulted")


# ---- low confidence -----------------------------------------------------------------------------


@pytest.mark.parametrize(
    "label", [name for name in sorted(EXPECTED_ROUTES) if name != "document_question"]
)
async def test_a_confidence_below_the_minimum_becomes_a_document_question(label: str) -> None:
    llm = FakeLlmClient([reply(intent_json(label, confidence=0.49))])

    outcome = await classify(llm)

    assert llm.calls == 1  # low confidence is not invalid output: no retry
    assert (outcome.intent, outcome.flag) == ("document_question", "intent_low_confidence")


async def test_a_confidence_exactly_at_the_minimum_is_accepted() -> None:
    llm = FakeLlmClient([reply(intent_json("identity", confidence=0.5))])

    outcome = await classify(llm)

    assert (outcome.intent, outcome.flag) == ("identity", None)


async def test_the_minimum_confidence_can_be_raised() -> None:
    llm = FakeLlmClient([reply(intent_json("identity", confidence=0.7))])

    outcome = await classify(llm, min_confidence=0.8)

    assert (outcome.intent, outcome.flag) == ("document_question", "intent_low_confidence")


async def test_the_minimum_confidence_can_be_lowered() -> None:
    llm = FakeLlmClient([reply(intent_json("identity", confidence=0.2))])

    outcome = await classify(llm, min_confidence=0.1)

    assert (outcome.intent, outcome.flag) == ("identity", None)


async def test_a_document_question_with_low_confidence_is_still_a_document_question() -> None:
    llm = FakeLlmClient([reply(intent_json("document_question", confidence=0.1))])

    outcome = await classify(llm)

    assert outcome.intent == "document_question"
