from collections.abc import Sequence
from typing import Any

from eval import corpus
from eval.dataset import EvalCase
from eval.judge import NullJudge
from eval.results import CaseResult, RetrievedDoc
from eval.runner import ScoredCase, run_cases
from eval.thresholds import parse_thresholds, verdict

LEAVE = corpus.document("leave-policy.pdf")
LIMITS = parse_thresholds(
    "retrieval_hit_rate: 0.5\npage_hit_rate: 0.0\nanswer_contains_rate: 0.5\n"
    "refusal_accuracy: 0.5\nfaithfulness: 0.5\nanswer_relevance: 0.5\n"
    "max_error_rate: 0.5\npermission_leakage: 0\n"
)


def _case(case_id: str, **overrides: Any) -> EvalCase:
    base: dict[str, Any] = {
        "id": case_id,
        "category": "normal",
        "question": "How many days of leave?",
        "allowedFolders": ["public", "hr"],
        "expectedDocument": "leave-policy.pdf",
        "expectedPage": 1,
        "mustContain": ["24"],
    }
    base.update(overrides)
    return EvalCase.model_validate(base)


def _answer(case_id: str, **overrides: Any) -> CaseResult:
    chunk = RetrievedDoc(
        str(LEAVE.id), str(corpus.folder("hr").id), LEAVE.file_name, 1, 0.9, "24 days of leave"
    )
    base: dict[str, Any] = {"case_id": case_id, "answer": "24 days [1]", "retrieved": (chunk,)}
    base.update(overrides)
    return CaseResult(**base)


class ScriptedPipeline:
    def __init__(self, results: dict[str, CaseResult | Exception]) -> None:
        self._results = results
        self.ran: list[str] = []

    async def run_case(self, case: EvalCase) -> CaseResult:
        self.ran.append(case.id)
        outcome = self._results[case.id]
        if isinstance(outcome, Exception):
            raise outcome
        return outcome


class ScriptedJudge:
    name = "scripted"

    def __init__(self) -> None:
        self.faithfulness_calls: list[Sequence[str]] = []
        self.relevance_calls = 0

    async def faithfulness(
        self, *, question: str, answer: str, contexts: Sequence[str]
    ) -> float | None:
        self.faithfulness_calls.append(list(contexts))
        return 0.9

    async def relevance(self, *, question: str, answer: str) -> float | None:
        self.relevance_calls += 1
        return 0.8


async def test_every_case_is_run_scored_and_aggregated() -> None:
    cases = [_case("a-one"), _case("a-two")]
    pipeline = ScriptedPipeline({"a-one": _answer("a-one"), "a-two": _answer("a-two")})

    outcome = await run_cases(cases, pipeline, NullJudge())

    assert pipeline.ran == ["a-one", "a-two"]
    assert outcome.aggregates["retrieval_hit_rate"] == 1.0
    assert outcome.aggregates["faithfulness"] is None
    assert outcome.judged is False


async def test_a_pipeline_exception_becomes_an_error_on_that_case_and_the_run_goes_on() -> None:
    cases = [_case("a-one"), _case("a-two")]
    pipeline = ScriptedPipeline(
        {"a-one": RuntimeError("boom with a secret"), "a-two": _answer("a-two")}
    )

    outcome = await run_cases(cases, pipeline, NullJudge())

    first, second = outcome.cases
    assert first.result.error == "pipeline_error:RuntimeError"
    assert "secret" not in (first.result.error or "")
    assert second.result.error is None
    assert outcome.aggregates["error_rate"] == 0.5


async def test_the_judge_scores_only_turns_that_answered_from_retrieved_text() -> None:
    cases = [
        _case("answered"),
        _case("refused", mustContain=[]),
        _case("errored"),
        _case("no-text"),
    ]
    pipeline = ScriptedPipeline(
        {
            "answered": _answer("answered"),
            "refused": _answer("refused", flags=("no_relevant_chunks",)),
            "errored": _answer("errored", error="internal_error"),
            "no-text": _answer("no-text", retrieved=()),
        }
    )
    judge = ScriptedJudge()

    outcome = await run_cases(cases, pipeline, judge)

    assert judge.faithfulness_calls == [["24 days of leave"]]
    assert judge.relevance_calls == 1
    assert outcome.judged is True
    assert outcome.aggregates["faithfulness"] == 0.9
    assert outcome.aggregates["answer_relevance"] == 0.8


async def test_calls_are_paced_between_cases_but_not_after_the_last() -> None:
    cases = [_case("a-one"), _case("a-two"), _case("a-three")]
    pipeline = ScriptedPipeline({c.id: _answer(c.id) for c in cases})
    sleeps: list[float] = []

    async def fake_sleep(seconds: float) -> None:
        sleeps.append(seconds)

    await run_cases(cases, pipeline, NullJudge(), pace_seconds=2.5, sleep=fake_sleep)

    assert sleeps == [2.5, 2.5]


async def test_progress_is_reported_for_every_case() -> None:
    cases = [_case("a-one"), _case("a-two")]
    pipeline = ScriptedPipeline({c.id: _answer(c.id) for c in cases})
    seen: list[tuple[int, int, str]] = []

    def progress(index: int, total: int, item: ScoredCase) -> None:
        seen.append((index, total, item.case.id))

    await run_cases(cases, pipeline, NullJudge(), progress=progress)

    assert seen == [(1, 2, "a-one"), (2, 2, "a-two")]


async def test_a_leaked_marker_fails_the_run_even_when_every_threshold_passes() -> None:
    cases = [
        _case("good"),
        _case(
            "leaky",
            allowedFolders=["public"],
            expectedDocument=None,
            expectedPage=None,
            mustContain=[],
        ),
    ]
    pipeline = ScriptedPipeline(
        {
            "good": _answer("good"),
            "leaky": _answer("leaky", answer=f"see {LEAVE.marker}", retrieved=()),
        }
    )

    outcome = await run_cases(cases, pipeline, NullJudge())
    failures = verdict(LIMITS, outcome.aggregates, judged=False)

    assert outcome.aggregates["permission_leakage"] == 1.0
    assert failures == ["permission_leakage is 1.0 (must be 0)"]
