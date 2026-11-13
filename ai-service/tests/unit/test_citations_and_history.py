"""Citation markers mapped to chunks (C6) and the conversation window (component 6)."""

import uuid

from app.core.chat_models import HistoryMessage
from app.core.citations import (
    Citation,
    build_citations,
    is_marker_body,
    parse_marker_body,
)
from app.core.history import window
from app.core.retrieval import RetrievedChunk


def chunk(n: int, name: str = "a.pdf", page: int = 1) -> RetrievedChunk:
    return RetrievedChunk(
        n=n,
        chunk_id=f"c{n}",
        document_id=f"doc-{n}",
        folder_id=str(uuid.uuid4()),
        file_name=name,
        page=page,
        chunk_no=n,
        text="text",
        score=0.9,
        injection_suspected=False,
    )


def test_marker_bodies_are_recognised() -> None:
    assert is_marker_body("3") is True
    assert is_marker_body("1, 2 ,3") is True
    assert is_marker_body("a") is False
    assert is_marker_body("") is False
    assert is_marker_body("1,") is False
    assert parse_marker_body("1, 22,333") == [1, 22, 333]
    assert parse_marker_body(chr(0x0967) + ", " + chr(0x0968)) == [1, 2]


def test_each_citation_names_its_own_chunk_file_and_page() -> None:
    chunks = [chunk(1, "leave.pdf", 3), chunk(2, "leave.pdf", 8), chunk(3, "travel.pdf", 1)]

    assert build_citations([2, 1], chunks) == [
        Citation(2, "doc-2", "leave.pdf", 8),
        Citation(1, "doc-1", "leave.pdf", 3),
    ]


def test_only_cited_chunks_are_listed_and_unknown_numbers_are_skipped() -> None:
    chunks = [chunk(1), chunk(2), chunk(3)]

    assert [c.n for c in build_citations([3, 9], chunks)] == [3]
    assert build_citations([], chunks) == []


def test_a_number_cited_twice_is_listed_once() -> None:
    assert [c.n for c in build_citations([1, 1, 2, 1], [chunk(1), chunk(2)])] == [1, 2]


def messages(*pairs: tuple[str, str]) -> list[HistoryMessage]:
    return [HistoryMessage(role=role, content=content) for role, content in pairs]  # type: ignore[arg-type]


def test_only_the_last_six_messages_are_used() -> None:
    history = messages(*[("user" if n % 2 == 0 else "assistant", f"m{n}") for n in range(10)])

    result = window(history)

    assert [m.content for m in result] == ["m4", "m5", "m6", "m7", "m8", "m9"]


def test_a_conversation_starts_with_the_user_and_ends_with_the_assistant() -> None:
    result = window(
        messages(("assistant", "orphan"), ("user", "q1"), ("assistant", "a1"), ("user", "q2"))
    )

    assert [(m.role, m.content) for m in result] == [("user", "q1"), ("assistant", "a1")]


def test_consecutive_messages_of_one_role_are_merged() -> None:
    result = window(messages(("user", "one"), ("user", "two"), ("assistant", "answer")))

    assert [(m.role, m.content) for m in result] == [
        ("user", "one\n\ntwo"),
        ("assistant", "answer"),
    ]


def test_empty_and_invisible_only_messages_are_dropped_and_hidden_characters_stripped() -> None:
    result = window(
        messages(
            ("user", "  "),
            ("user", "hel" + chr(0x200B) + "lo"),
            ("assistant", chr(0xE0041)),
            ("assistant", "hi"),
        )
    )

    assert [(m.role, m.content) for m in result] == [("user", "hello"), ("assistant", "hi")]


def test_no_history_gives_an_empty_window() -> None:
    assert window([]) == []
    assert window(messages(("user", "only a question"))) == []
