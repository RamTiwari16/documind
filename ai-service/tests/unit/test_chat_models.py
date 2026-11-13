"""The request contract of `POST /v1/chat` and the wire form of the events (C9, C10)."""

import json
import uuid
from typing import Any

import pytest
from pydantic import ValidationError

from app.adapters.llm.base import LlmMessage, LlmRequest, LlmUnavailableError
from app.adapters.llm.fake import FakeLlmClient, FakeTurn, fail, reply
from app.core.chat_models import (
    ChatRequest,
    CitationsEvent,
    DoneEvent,
    ErrorEvent,
    MetaEvent,
    TokenEvent,
    format_sse,
)
from app.core.citations import Citation


def body(**changes: Any) -> dict[str, Any]:
    base: dict[str, Any] = {
        "chatId": str(uuid.uuid4()),
        "correlationId": "abc-123",
        "question": "What is the leave policy?",
        "user": {
            "id": str(uuid.uuid4()),
            "name": "Asha Rao",
            "role": "Viewer",
            "department": "HR",
            "language": "en",
        },
        "allowedFolderIds": [str(uuid.uuid4())],
        "allowedTools": [],
        "memories": [],
        "history": {"summary": None, "messages": []},
        "contextToken": None,
    }
    return {**base, **changes}


def test_a_request_in_the_contract_shape_is_accepted() -> None:
    request = ChatRequest.model_validate(body())

    assert request.question == "What is the leave policy?"
    assert request.user.role == "Viewer"
    assert request.user.language == "en"
    assert len(request.allowed_folder_ids) == 1
    assert request.history.messages == []
    assert request.context_token is None


def test_fields_the_api_may_add_later_are_ignored() -> None:
    request = ChatRequest.model_validate(body(newField="x", user={**body()["user"], "extra": 1}))

    assert request.question


def test_the_question_is_trimmed_before_its_length_is_checked() -> None:
    assert ChatRequest.model_validate(body(question="   hi   ")).question == "hi"
    assert len(ChatRequest.model_validate(body(question=" " + "x" * 2000 + " ")).question) == 2000


@pytest.mark.parametrize("question", ["", "   ", "x" * 2001, chr(0x200B) * 5, 42, None])
def test_an_empty_too_long_or_invisible_question_is_rejected(question: Any) -> None:
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(question=question))


def test_invisible_characters_are_removed_from_the_question() -> None:
    request = ChatRequest.model_validate(
        body(question="ignore" + chr(0x200B) + " this" + chr(0xE0041))
    )

    assert request.question == "ignore this"


def test_nulls_for_optional_values_mean_empty_not_invalid() -> None:
    payload = body(
        user={**body()["user"], "department": None},
        allowedTools=None,
        memories=None,
        history={"summary": None, "messages": None},
    )

    request = ChatRequest.model_validate(payload)

    assert request.user.department == ""
    assert request.allowed_tools == []
    assert request.memories == []
    assert request.history.messages == []


def test_a_null_folder_list_is_rejected_not_read_as_empty_or_everything() -> None:
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(allowedFolderIds=None))


def test_the_folder_list_is_required_so_a_missing_list_can_never_mean_everything() -> None:
    payload = body()
    del payload["allowedFolderIds"]

    with pytest.raises(ValidationError):
        ChatRequest.model_validate(payload)


def test_an_empty_folder_list_is_valid_and_means_no_folders() -> None:
    assert ChatRequest.model_validate(body(allowedFolderIds=[])).allowed_folder_ids == []


def test_at_most_five_hundred_folders_are_accepted() -> None:
    ok = [str(uuid.uuid4()) for _ in range(500)]

    assert len(ChatRequest.model_validate(body(allowedFolderIds=ok)).allowed_folder_ids) == 500
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(allowedFolderIds=[*ok, str(uuid.uuid4())]))


def test_a_folder_id_must_be_a_uuid() -> None:
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(allowedFolderIds=["not-a-uuid"]))


def test_at_most_twenty_history_messages_are_accepted() -> None:
    messages = [{"role": "user" if n % 2 == 0 else "assistant", "content": "m"} for n in range(20)]

    assert (
        len(ChatRequest.model_validate(body(history={"messages": messages})).history.messages) == 20
    )
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(history={"messages": [*messages, messages[0]]}))


@pytest.mark.parametrize(
    "changes",
    [
        {"chatId": "nope"},
        {"user": {"id": str(uuid.uuid4()), "name": "A", "role": "Root", "language": "en"}},
        {"user": {"id": str(uuid.uuid4()), "name": "A", "role": "Viewer", "language": "fr"}},
        {"user": {"id": str(uuid.uuid4()), "name": "x" * 201, "role": "Viewer", "language": "en"}},
        {"history": {"messages": [{"role": "system", "content": "x"}]}},
        {"memories": [{"id": str(uuid.uuid4()), "text": "x" * 501}]},
        {"correlationId": "x" * 129},
        {"contextToken": "x" * 5000},
    ],
)
def test_nonsense_in_the_request_is_rejected(changes: dict[str, Any]) -> None:
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(**changes))


def test_the_context_token_is_never_shown_in_a_repr() -> None:
    request = ChatRequest.model_validate(body(contextToken="very-secret-token"))

    assert "very-secret-token" not in repr(request)


def test_sse_events_are_written_with_one_line_of_json() -> None:
    assert format_sse(MetaEvent("gem", "system.v1")) == (
        'event: meta\ndata: {"intent":"document_question","model":"gem",'
        '"templateVersion":"system.v1"}\n\n'
    )
    assert format_sse(TokenEvent("Hello")) == 'event: token\ndata: {"text":"Hello"}\n\n'
    assert format_sse(DoneEvent(10, 5, True, ("a", "b"))) == (
        'event: done\ndata: {"tokensIn":10,"tokensOut":5,"fallbackUsed":true,'
        '"guardrailFlags":["a","b"]}\n\n'
    )
    assert format_sse(ErrorEvent("llm_timeout", "Too slow.")) == (
        'event: error\ndata: {"code":"llm_timeout","message":"Too slow."}\n\n'
    )
    assert format_sse(CitationsEvent((Citation(2, "doc", "a.pdf", 7),))) == (
        'event: citations\ndata: {"citations":[{"n":2,"documentId":"doc",'
        '"fileName":"a.pdf","page":7}]}\n\n'
    )


def test_an_event_with_newlines_and_line_separators_stays_on_one_data_line() -> None:
    text = "line one\nline two\r\nthree" + chr(0x2028) + "four" + chr(0x2029) + "five"

    wire = format_sse(TokenEvent(text))

    head, data, blank = wire.split("\n", 2)
    assert head == "event: token"
    assert data.startswith("data: ")
    assert blank == "\n"
    assert chr(0x2028) not in wire
    assert chr(0x2029) not in wire
    assert json.loads(data.removeprefix("data: "))["text"] == text


def test_hindi_text_is_written_as_it_is_not_as_escapes() -> None:
    wire = format_sse(TokenEvent("नमस्ते"))

    assert "नमस्ते" in wire
    assert json.loads(wire.split("data: ")[1])["text"] == "नमस्ते"


def test_an_empty_citations_event_is_an_empty_list() -> None:
    assert format_sse(CitationsEvent(())) == 'event: citations\ndata: {"citations":[]}\n\n'


# ---- the scriptable fake LLM (the test double the other tests rely on) ------------------------


async def read_into(llm: FakeLlmClient, request: LlmRequest, seen: list[object]) -> None:
    async for event in llm.stream(request):
        seen.append(event)


async def test_the_fake_llm_plays_its_script_in_order_and_records_what_it_was_sent() -> None:
    llm = FakeLlmClient([reply("one"), reply("two")])
    first = LlmRequest(
        task="answer", system="S", messages=(LlmMessage("user", "Q1"),), max_output_tokens=5
    )
    second = LlmRequest(task="rewrite", messages=(LlmMessage("user", "Q2"),), max_output_tokens=5)

    a = await llm.complete(first)
    b = await llm.complete(second)

    assert (a.text, b.text) == ("one", "two")
    assert llm.calls == 2
    assert llm.requests == [first, second]
    assert llm.prompts("answer") == ["S\nQ1"]
    assert llm.model_for("answer") == "fake-main"
    assert llm.model_for("rewrite") == "fake-small"


async def test_the_fake_llm_can_fail_before_or_after_some_tokens() -> None:
    llm = FakeLlmClient(
        [fail(LlmUnavailableError()), fail(LlmUnavailableError(), after=["partial"])]
    )
    request = LlmRequest(task="answer", messages=(LlmMessage("user", "Q"),), max_output_tokens=5)

    with pytest.raises(LlmUnavailableError):
        await llm.complete(request)
    seen: list[object] = []
    with pytest.raises(LlmUnavailableError):
        await read_into(llm, request, seen)

    assert len(seen) == 1


async def test_the_fake_llm_asks_a_responder_when_the_script_is_empty() -> None:
    llm = FakeLlmClient(responder=lambda request: f"echo: {request.messages[0].content}")
    request = LlmRequest(
        task="answer", messages=(LlmMessage("user", "hello"),), max_output_tokens=5
    )

    assert (await llm.complete(request)).text == "echo: hello"
    llm.responder = lambda _: FakeTurn(chunks=("a", "b"), tokens_in=3, tokens_out=2)
    completion = await llm.complete(request)
    assert (completion.text, completion.tokens_in, completion.tokens_out) == ("ab", 3, 2)


async def test_a_fake_llm_with_nothing_scripted_fails_loudly() -> None:
    request = LlmRequest(task="answer", messages=(LlmMessage("user", "x"),), max_output_tokens=5)

    with pytest.raises(AssertionError):
        await FakeLlmClient().complete(request)
