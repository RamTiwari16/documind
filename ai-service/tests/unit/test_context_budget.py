"""The token budget (C5): never exceeded, best chunks kept, system kept, spec trim order."""

import random
import uuid

import pytest

from app.core.chat_models import ChatUser, HistoryMessage
from app.core.context_budget import (
    BudgetLimits,
    chunk_tokens,
    fit_context,
    memories_tokens,
    message_tokens,
)
from app.core.fallback import NOT_FOUND
from app.core.prompt_builder import PromptBuilder
from app.core.retrieval import RetrievedChunk
from app.core.tokens import estimate_tokens


def chunk(
    n: int, words: int = 100, score: float | None = None, name: str = "doc.pdf"
) -> RetrievedChunk:
    return RetrievedChunk(
        n=n,
        chunk_id=f"id-{n}",
        document_id=str(uuid.uuid4()),
        folder_id=str(uuid.uuid4()),
        file_name=name,
        page=n,
        chunk_no=n,
        text=" ".join(["word"] * words),
        score=score if score is not None else 1.0 - n / 100,
        injection_suspected=False,
    )


def conversation(pairs: int, words: int = 50) -> list[HistoryMessage]:
    messages: list[HistoryMessage] = []
    for number in range(pairs):
        messages.append(HistoryMessage(role="user", content=f"q{number} " + "ask " * words))
        messages.append(HistoryMessage(role="assistant", content=f"a{number} " + "say " * words))
    return messages


def fit(
    *,
    limits: BudgetLimits | None = None,
    chunks: list[RetrievedChunk] | None = None,
    history: list[HistoryMessage] | None = None,
    memories: list[str] | None = None,
    system_tokens: int = 200,
    question_tokens: int = 30,
):  # type: ignore[no-untyped-def]
    return fit_context(
        limits=limits or BudgetLimits(),
        system_tokens=system_tokens,
        question_tokens=question_tokens,
        chunks=chunks if chunks is not None else [chunk(n) for n in range(1, 7)],
        history=history if history is not None else [],
        memories=memories if memories is not None else [],
    )


def test_the_defaults_are_the_numbers_of_the_spec() -> None:
    limits = BudgetLimits()

    assert (limits.system, limits.user_context, limits.memories) == (800, 200, 200)
    assert (limits.history, limits.documents, limits.answer) == (1500, 4000, 1000)
    assert limits.total_input == 800 + 200 + 200 + 1500 + 4000


def test_everything_that_fits_is_kept_untouched() -> None:
    fitted = fit(history=conversation(2, words=10), memories=["Prefers short answers"])

    assert len(fitted.chunks) == 6
    assert len(fitted.history) == 4
    assert fitted.memories == ["Prefers short answers"]
    assert fitted.trimmed is False


def test_the_oldest_history_goes_first_and_the_newest_stays() -> None:
    history = conversation(8, words=60)  # about 8 * 2 * 80 tokens

    fitted = fit(limits=BudgetLimits(history=500), history=history)

    assert fitted.history_tokens <= 500
    assert fitted.trimmed is True
    assert fitted.history == history[-len(fitted.history) :]
    assert fitted.history[-1] == history[-1]
    assert fitted.history[0].role == "user"  # a conversation never starts with the assistant


def test_the_lowest_scoring_chunks_go_first_and_the_best_is_kept() -> None:
    chunks = [chunk(n, words=300) for n in range(1, 7)]  # rank 1 is the best

    fitted = fit(limits=BudgetLimits(documents=900), chunks=chunks)

    assert fitted.documents_tokens <= 900
    assert [c.n for c in fitted.chunks] == list(range(1, len(fitted.chunks) + 1))
    assert 1 <= len(fitted.chunks) < 6
    assert fitted.trimmed is True


def test_a_chunk_is_dropped_whole_never_cut() -> None:
    big = chunk(1, words=2000)

    fitted = fit(limits=BudgetLimits(documents=500), chunks=[big])

    assert fitted.chunks == []


def test_memories_are_trimmed_to_their_own_cap() -> None:
    memories = [f"Preference number {n}: " + "detail " * 30 for n in range(10)]

    fitted = fit(limits=BudgetLimits(memories=100), memories=memories)

    assert fitted.memories_tokens <= 100
    assert fitted.memories == memories[: len(fitted.memories)]
    assert len(fitted.memories) < 10


def test_the_system_prompt_is_never_trimmed() -> None:
    limits = BudgetLimits(input_total=300)

    fitted = fit(limits=limits, system_tokens=5000, history=conversation(3), memories=["m"])

    assert fitted.system_tokens == 5000  # untouched, even though it alone is over the total
    assert fitted.chunks == []
    assert fitted.history == []
    assert fitted.memories == []


def test_when_the_total_is_too_large_history_goes_before_chunks_and_chunks_before_memories() -> (
    None
):
    chunks = [chunk(n, words=120) for n in range(1, 5)]
    history = conversation(4, words=60)
    memories = ["Prefers short answers", "Likes tables"]
    full = fit(chunks=chunks, history=history, memories=memories).input_tokens

    for total in range(full, 0, -23):
        fitted = fit(
            limits=BudgetLimits(history=10_000, documents=10_000, input_total=total),
            chunks=chunks,
            history=history,
            memories=memories,
        )
        history_trimmed = len(fitted.history) < len(history)
        chunks_trimmed = len(fitted.chunks) < len(chunks)
        memories_trimmed = len(fitted.memories) < len(memories)
        if chunks_trimmed:
            assert fitted.history == [], f"chunks were cut at {total} while history remained"
        if memories_trimmed:
            assert fitted.chunks == [], f"memories were cut at {total} while chunks remained"
        assert history_trimmed or not chunks_trimmed
        if fitted.input_tokens > total:
            # nothing left to trim but the system prompt and the question
            assert (fitted.chunks, fitted.history, fitted.memories) == ([], [], [])


def test_random_inputs_never_break_a_cap_or_the_total() -> None:
    rng = random.Random(2024)
    for _ in range(80):
        limits = BudgetLimits(
            memories=rng.randint(0, 300),
            history=rng.randint(0, 2000),
            documents=rng.randint(0, 5000),
            input_total=rng.choice([None, rng.randint(200, 6000)]),
        )
        chunks = [chunk(n, words=rng.randint(1, 600)) for n in range(1, rng.randint(1, 8))]
        history = conversation(rng.randint(0, 6), words=rng.randint(1, 120))
        memories = [f"memory {n} " + "x" * rng.randint(1, 150) for n in range(rng.randint(0, 5))]
        system = rng.randint(50, 900)
        question = rng.randint(1, 500)

        fitted = fit_context(
            limits=limits,
            system_tokens=system,
            question_tokens=question,
            chunks=chunks,
            history=history,
            memories=memories,
        )

        assert fitted.memories_tokens <= limits.memories
        assert fitted.history_tokens <= limits.history
        assert fitted.documents_tokens <= limits.documents
        assert fitted.input_tokens <= max(limits.total_input, system + question)
        assert fitted.system_tokens == system
        assert [c.n for c in fitted.chunks] == sorted(c.n for c in fitted.chunks)
        assert fitted.chunks == chunks[: len(fitted.chunks)]  # the best ranks are the ones kept
        assert fitted.history == history[len(history) - len(fitted.history) :]
        assert fitted.memories == memories[: len(fitted.memories)]
        assert not fitted.history or fitted.history[0].role == "user"


def test_the_cost_of_a_chunk_covers_its_real_rendering() -> None:
    builder = PromptBuilder()
    worst = [chunk(n, words=400, name="x" * 119 + ".pdf") for n in (1, 12, 99, 999)]
    for item in worst:
        block = builder.render_qa(chunks=[item], question="").split("</documents>")[0]
        block = block.removeprefix("<documents>")

        assert estimate_tokens(block) <= chunk_tokens(item)


def test_the_cost_of_a_message_covers_its_content() -> None:
    message = HistoryMessage(role="user", content="hello there")

    assert message_tokens(message) > estimate_tokens("hello there")


def test_no_memories_cost_nothing() -> None:
    assert memories_tokens([]) == 0
    assert memories_tokens(["x"]) > 0


@pytest.mark.parametrize("user_context", [200, 120, 60])
def test_the_user_line_always_fits_the_user_context_budget(user_context: int) -> None:
    limits = BudgetLimits(user_context=user_context)
    worst_case = "9" * 200  # digits cost a whole token each in the estimator
    user = ChatUser(
        id=uuid.uuid4(), name=worst_case, role="Manager", department=worst_case, language="hi"
    )
    builder = PromptBuilder()
    with_user = builder.render_system(
        user=user,
        memories=[],
        canary="qx-0011223344556677",
        fallback_message="x",
        field_chars=limits.user_field_chars,
    )
    bare = builder.render_system(
        user=ChatUser(id=uuid.uuid4(), name="a", role="Manager", department="a", language="hi"),
        memories=[],
        canary="qx-0011223344556677",
        fallback_message="x",
        field_chars=limits.user_field_chars,
    )

    assert estimate_tokens(with_user) - estimate_tokens(bare) <= user_context


def test_the_default_system_prompt_fits_its_budget_with_the_longest_user_and_memories() -> None:
    limits = BudgetLimits()
    user = ChatUser(
        id=uuid.uuid4(), name="9" * 200, role="Manager", department="9" * 200, language="hi"
    )
    system = PromptBuilder().render_system(
        user=user,
        memories=["m" * 300] * 3,
        canary="qx-0011223344556677",
        fallback_message=NOT_FOUND["hi"],
        field_chars=limits.user_field_chars,
    )

    assert estimate_tokens(system) <= limits.system + limits.user_context + limits.memories
