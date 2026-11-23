"""The M5 additions to the `POST /v1/chat` contract (docs/plan/M5.md, "Pinned contracts").

Request: `folders` (optional, at most 500 `{id, name}` entries, null means empty), `history.summary`
up to 4,000 characters. Events: `memory` and `summary`, written by `format_sse`, never sent on to
Angular (that is the .NET side).
"""

import json
import typing
import uuid
from typing import Any

import pytest
from pydantic import ValidationError

from app.core.chat_models import (
    ChatEvent,
    ChatRequest,
    DoneEvent,
    FolderInfo,
    MemoryEvent,
    MetaEvent,
    SummaryEvent,
    format_sse,
)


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


def folder(name: str = "HR") -> dict[str, str]:
    return {"id": str(uuid.uuid4()), "name": name}


# ---- the folder names ---------------------------------------------------------------------------


def test_a_request_without_folders_has_an_empty_list() -> None:
    assert ChatRequest.model_validate(body()).folders == []


def test_a_null_folders_list_means_empty_not_invalid() -> None:
    assert ChatRequest.model_validate(body(folders=None)).folders == []


def test_folders_are_read_as_an_id_and_a_name() -> None:
    entry = folder("HR Policies")

    request = ChatRequest.model_validate(body(folders=[entry]))

    [info] = request.folders
    assert isinstance(info, FolderInfo)
    assert info.id == uuid.UUID(entry["id"])
    assert info.name == "HR Policies"


def test_a_folder_info_can_be_built_in_code() -> None:
    identifier = uuid.uuid4()

    assert FolderInfo(id=identifier, name="Finance").name == "Finance"


def test_at_most_five_hundred_folder_names_are_accepted() -> None:
    ok = [folder(f"f{n}") for n in range(500)]

    assert len(ChatRequest.model_validate(body(folders=ok)).folders) == 500
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(folders=[*ok, folder("one more")]))


def test_a_folder_name_of_two_hundred_characters_is_accepted_and_longer_is_not() -> None:
    assert ChatRequest.model_validate(body(folders=[folder("x" * 200)])).folders
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(folders=[folder("x" * 201)]))


@pytest.mark.parametrize(
    "entry",
    [
        {"id": "not-a-uuid", "name": "HR"},
        {"name": "HR"},
        {"id": str(uuid.uuid4())},
        {"id": str(uuid.uuid4()), "name": 5},
        "HR",
    ],
)
def test_a_malformed_folder_entry_is_rejected(entry: Any) -> None:
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(folders=[entry]))


def test_fields_the_api_may_add_to_a_folder_entry_later_are_ignored() -> None:
    request = ChatRequest.model_validate(body(folders=[{**folder(), "canWrite": True}]))

    assert len(request.folders) == 1


def test_the_folder_names_never_widen_the_allowed_folders() -> None:
    allowed = str(uuid.uuid4())

    request = ChatRequest.model_validate(
        body(allowedFolderIds=[allowed], folders=[folder("Finance"), folder("Legal")])
    )

    assert request.allowed_folder_ids == [uuid.UUID(allowed)]
    assert len(request.folders) == 2  # the names are only a lookup table for a hint


# ---- the history summary ------------------------------------------------------------------------


def test_a_history_summary_of_four_thousand_characters_is_accepted() -> None:
    request = ChatRequest.model_validate(body(history={"summary": "s" * 4_000, "messages": []}))

    assert request.history.summary == "s" * 4_000


def test_a_longer_history_summary_is_rejected() -> None:
    with pytest.raises(ValidationError):
        ChatRequest.model_validate(body(history={"summary": "s" * 4_001, "messages": []}))


def test_a_null_history_summary_is_accepted() -> None:
    assert ChatRequest.model_validate(body()).history.summary is None


# ---- the two new events -------------------------------------------------------------------------


def test_the_memory_event_has_the_wire_name_memory_and_one_field() -> None:
    event = MemoryEvent("Prefers short answers")

    assert event.name == "memory"
    assert event.payload() == {"text": "Prefers short answers"}
    assert event.text == "Prefers short answers"


def test_the_summary_event_has_the_wire_name_summary_and_camel_case_fields() -> None:
    event = SummaryEvent("Earlier the user asked about leave.", 8)

    assert event.name == "summary"
    assert event.payload() == {"text": "Earlier the user asked about leave.", "coversMessages": 8}
    assert (event.text, event.covers_messages) == ("Earlier the user asked about leave.", 8)


def test_the_new_events_are_part_of_the_event_union() -> None:
    members = typing.get_args(ChatEvent)

    assert MemoryEvent in members
    assert SummaryEvent in members


def test_a_memory_event_is_written_as_one_sse_event() -> None:
    assert format_sse(MemoryEvent("Prefers short answers")) == (
        'event: memory\ndata: {"text":"Prefers short answers"}\n\n'
    )


def test_a_summary_event_is_written_as_one_sse_event() -> None:
    assert format_sse(SummaryEvent("Earlier talk.", 7)) == (
        'event: summary\ndata: {"text":"Earlier talk.","coversMessages":7}\n\n'
    )


def test_the_new_events_keep_hindi_text_and_stay_on_one_data_line() -> None:
    text = "मैं छोटे उत्तर पसंद करता हूँ\nदूसरी पंक्ति" + chr(0x2028) + "तीसरी"

    for event in (MemoryEvent(text), SummaryEvent(text, 3)):
        wire = format_sse(event)

        head, data, blank = wire.split("\n", 2)
        assert head == f"event: {event.name}"
        assert data.startswith("data: ")
        assert blank == "\n"
        assert chr(0x2028) not in wire
        assert json.loads(data.removeprefix("data: "))["text"] == text
        assert "मैं छोटे" in wire  # written as it is, not as escapes


def test_the_meta_event_carries_the_intent_label_and_the_direct_template_version() -> None:
    event = MetaEvent("none", "direct.v1", "identity")

    assert format_sse(event) == (
        'event: meta\ndata: {"intent":"identity","model":"none","templateVersion":"direct.v1"}\n\n'
    )


def test_an_event_that_ends_a_turn_is_still_the_done_event() -> None:
    assert format_sse(DoneEvent(1, 2, False, ("memory_requested",))) == (
        'event: done\ndata: {"tokensIn":1,"tokensOut":2,"fallbackUsed":false,'
        '"guardrailFlags":["memory_requested"]}\n\n'
    )
