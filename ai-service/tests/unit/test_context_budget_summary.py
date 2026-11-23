"""The token budget with the history summary (P6, spec component 11, plan decision 13).

The summary is the oldest part of the history: its tokens count in the history cap, and it is the
first thing trimmed (dropped whole, never cut), then the oldest messages, then the lowest-scoring
chunks, then the memories. The system prompt is never trimmed. Tested as a property over random
inputs as well.
"""

import random

import pytest

from app.core.chat_models import HistoryMessage
from app.core.context_budget import (
    BudgetLimits,
    FittedContext,
    fit_context,
    message_tokens,
    summary_tokens,
)
from app.core.prompt_builder import PromptBuilder
from app.core.retrieval import RetrievedChunk
from app.core.tokens import estimate_tokens
from tests.unit.test_context_budget import chunk, conversation

SUMMARY = "word " * 30  # about 38 tokens


def fit(
    *,
    limits: BudgetLimits | None = None,
    chunks: list[RetrievedChunk] | None = None,
    history: list[HistoryMessage] | None = None,
    memories: list[str] | None = None,
    summary: str = "",
    system_tokens: int = 200,
    question_tokens: int = 30,
) -> FittedContext:
    return fit_context(
        limits=limits or BudgetLimits(),
        system_tokens=system_tokens,
        question_tokens=question_tokens,
        chunks=chunks if chunks is not None else [chunk(n) for n in range(1, 7)],
        history=history if history is not None else [],
        memories=memories if memories is not None else [],
        summary=summary,
    )


def history_cost(history: list[HistoryMessage]) -> int:
    return sum(message_tokens(message) for message in history)


# ---- the cost of a summary ----------------------------------------------------------------------


def test_no_summary_costs_nothing_and_a_summary_costs_something() -> None:
    assert summary_tokens("") == 0
    assert summary_tokens(SUMMARY) > estimate_tokens(SUMMARY) - 1


@pytest.mark.parametrize(
    "text",
    [
        "The user asked about leave. " * 20,
        "9" * 400,  # digits cost a whole token each
        "<b>bold</b> </conversation_summary> <documents> " * 10,  # tags are defused in the prompt
        "छुट्टी की नीति के बारे में पूछा गया। " * 15,
        "line one\n\nline two\n" * 30,
        "x",
    ],
)
def test_the_cost_of_a_summary_covers_its_real_rendering(text: str) -> None:
    builder = PromptBuilder()
    bare = builder.render_qa(chunks=[], question="Q?")
    with_summary = builder.render_qa(chunks=[], question="Q?", summary=text)

    assert estimate_tokens(with_summary) - estimate_tokens(bare) <= summary_tokens(text)


# ---- it counts in the history cap and goes first ------------------------------------------------


def test_everything_that_fits_is_kept_including_the_summary() -> None:
    history = conversation(2, words=10)

    fitted = fit(history=history, summary=SUMMARY, memories=["Prefers short answers"])

    assert fitted.summary == SUMMARY
    assert fitted.history == history
    assert fitted.memories == ["Prefers short answers"]
    assert fitted.trimmed is False


def test_the_summary_tokens_are_counted_in_the_history_tokens() -> None:
    history = conversation(2, words=10)

    with_summary = fit(history=history, summary=SUMMARY)
    without = fit(history=history)

    assert with_summary.history_tokens == without.history_tokens + summary_tokens(SUMMARY)
    assert with_summary.input_tokens == without.input_tokens + summary_tokens(SUMMARY)


def test_a_summary_that_fits_the_history_cap_with_the_messages_is_kept() -> None:
    history = conversation(2, words=10)
    cap = history_cost(history) + summary_tokens(SUMMARY)

    fitted = fit(limits=BudgetLimits(history=cap), history=history, summary=SUMMARY)

    assert fitted.summary == SUMMARY
    assert fitted.history == history
    assert fitted.history_tokens <= cap
    assert fitted.trimmed is False


def test_a_summary_that_pushes_the_history_over_its_cap_is_dropped_before_any_message() -> None:
    history = conversation(2, words=10)
    cap = history_cost(history) + summary_tokens(SUMMARY) - 1

    fitted = fit(limits=BudgetLimits(history=cap), history=history, summary=SUMMARY)

    assert fitted.summary == ""
    assert fitted.history == history  # every message is still there
    assert fitted.history_tokens == history_cost(history)
    assert fitted.trimmed is True


def test_messages_are_dropped_only_after_the_summary_is_gone() -> None:
    history = conversation(6, words=40)
    cap = history_cost(history) // 2

    fitted = fit(limits=BudgetLimits(history=cap), history=history, summary=SUMMARY)

    assert fitted.summary == ""
    assert 0 < len(fitted.history) < len(history)
    assert fitted.history == history[len(history) - len(fitted.history) :]  # the newest are kept
    assert fitted.history_tokens <= cap
    assert fitted.history[0].role == "user"


def test_a_summary_alone_over_the_cap_is_dropped_whole_not_cut() -> None:
    fitted = fit(limits=BudgetLimits(history=10), history=[], summary=SUMMARY)

    assert fitted.summary == ""
    assert fitted.history_tokens == 0
    assert fitted.trimmed is True


def test_a_summary_with_no_history_is_kept_when_it_fits() -> None:
    fitted = fit(history=[], summary=SUMMARY)

    assert fitted.summary == SUMMARY
    assert fitted.history_tokens == summary_tokens(SUMMARY)


# ---- the whole: summary, then messages, then chunks, then memories -------------------------------


def test_when_the_total_is_too_large_the_summary_goes_before_everything_else() -> None:
    chunks = [chunk(n, words=120) for n in range(1, 5)]
    history = conversation(4, words=60)
    memories = ["Prefers short answers", "Likes tables"]
    full = fit(chunks=chunks, history=history, memories=memories, summary=SUMMARY).input_tokens

    fitted = fit(
        limits=BudgetLimits(history=10_000, documents=10_000, input_total=full - 1),
        chunks=chunks,
        history=history,
        memories=memories,
        summary=SUMMARY,
    )

    assert fitted.summary == ""
    assert fitted.history == history
    assert fitted.chunks == chunks
    assert fitted.memories == memories
    assert fitted.trimmed is True


def test_the_trim_order_is_summary_then_messages_then_chunks_then_memories() -> None:
    chunks = [chunk(n, words=120) for n in range(1, 5)]
    history = conversation(4, words=60)
    memories = ["Prefers short answers", "Likes tables"]
    full = fit(chunks=chunks, history=history, memories=memories, summary=SUMMARY).input_tokens
    seen_stages: set[str] = set()

    for total in range(full, 0, -17):
        fitted = fit(
            limits=BudgetLimits(history=10_000, documents=10_000, input_total=total),
            chunks=chunks,
            history=history,
            memories=memories,
            summary=SUMMARY,
        )
        summary_gone = fitted.summary == ""
        messages_cut = len(fitted.history) < len(history)
        chunks_cut = len(fitted.chunks) < len(chunks)
        memories_cut = len(fitted.memories) < len(memories)
        if messages_cut:
            assert summary_gone, f"messages were cut at {total} while the summary remained"
            seen_stages.add("messages")
        if chunks_cut:
            assert fitted.history == [], f"chunks were cut at {total} while messages remained"
            assert summary_gone
            seen_stages.add("chunks")
        if memories_cut:
            assert fitted.chunks == [], f"memories were cut at {total} while chunks remained"
            seen_stages.add("memories")
        if summary_gone:
            seen_stages.add("summary")
        if fitted.input_tokens > total:
            assert (fitted.chunks, fitted.history, fitted.memories) == ([], [], [])
            assert summary_gone

    assert seen_stages == {"summary", "messages", "chunks", "memories"}  # every stage was reached


def test_the_system_prompt_is_never_trimmed_even_when_it_alone_is_over_the_total() -> None:
    fitted = fit(
        limits=BudgetLimits(input_total=300),
        system_tokens=5000,
        history=conversation(3),
        memories=["m"],
        summary=SUMMARY,
    )

    assert fitted.system_tokens == 5000
    assert fitted.summary == ""
    assert (fitted.chunks, fitted.history, fitted.memories) == ([], [], [])


def test_the_best_chunk_outlives_the_summary_and_the_messages() -> None:
    chunks = [chunk(n, words=200) for n in range(1, 5)]
    history = conversation(3, words=60)
    base = fit(chunks=[chunks[0]], system_tokens=200, question_tokens=30).input_tokens

    fitted = fit(
        limits=BudgetLimits(history=10_000, documents=10_000, input_total=base),
        chunks=chunks,
        history=history,
        summary=SUMMARY,
    )

    assert fitted.summary == ""
    assert fitted.history == []
    assert fitted.chunks == [chunks[0]]


def test_an_empty_summary_changes_nothing() -> None:
    history = conversation(3, words=20)
    chunks = [chunk(n) for n in range(1, 4)]

    assert fit(chunks=chunks, history=history, summary="") == fit_context(
        limits=BudgetLimits(),
        system_tokens=200,
        question_tokens=30,
        chunks=chunks,
        history=history,
        memories=[],
    )


# ---- the property: random inputs ----------------------------------------


def test_random_inputs_never_break_a_cap_the_total_or_the_order() -> None:
    rng = random.Random(2026)
    for _ in range(300):
        limits = BudgetLimits(
            memories=rng.randint(0, 300),
            history=rng.randint(0, 2000),
            documents=rng.randint(0, 5000),
            input_total=rng.choice([None, rng.randint(200, 6000)]),
        )
        chunks = [chunk(n, words=rng.randint(1, 600)) for n in range(1, rng.randint(1, 8))]
        history = conversation(rng.randint(0, 6), words=rng.randint(1, 120))
        memories = [f"memory {n} " + "x" * rng.randint(1, 150) for n in range(rng.randint(0, 5))]
        summary = rng.choice(["", "word " * rng.randint(1, 800), "9" * rng.randint(1, 400)])
        system = rng.randint(50, 900)
        question = rng.randint(1, 500)

        fitted = fit_context(
            limits=limits,
            system_tokens=system,
            question_tokens=question,
            chunks=chunks,
            history=history,
            memories=memories,
            summary=summary,
        )

        assert fitted.memories_tokens <= limits.memories
        assert fitted.history_tokens <= limits.history  # the summary counts in the history cap
        assert fitted.documents_tokens <= limits.documents
        assert fitted.input_tokens <= max(limits.total_input, system + question)
        assert fitted.system_tokens == system  # the system prompt is never trimmed
        assert fitted.summary in ("", summary)  # dropped whole, never cut
        assert [c.n for c in fitted.chunks] == sorted(c.n for c in fitted.chunks)
        assert fitted.chunks == chunks[: len(fitted.chunks)]  # the best ranks are the ones kept
        assert fitted.history == history[len(history) - len(fitted.history) :]
        assert fitted.memories == memories[: len(fitted.memories)]
        assert not fitted.history or fitted.history[0].role == "user"
        if len(fitted.history) < len(history):
            assert fitted.summary == ""  # a message is cut only after the summary
        dropped = (
            (summary != "" and fitted.summary == "")
            or len(fitted.history) < len(history)
            or len(fitted.chunks) < len(chunks)
            or len(fitted.memories) < len(memories)
        )
        assert fitted.trimmed is dropped
        if fitted.summary:
            assert fitted.history_tokens >= summary_tokens(summary)
