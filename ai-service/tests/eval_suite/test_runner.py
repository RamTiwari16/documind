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
    "max_error_rate: 0.5\nmin_judge_coverage: 0.5\npermission_leakage: 0\n"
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


class FlakyPipeline:
    """Fails with `code` for the first `failures` calls of each case, then answers."""

    def __init__(self, code: str, failures: int) -> None:
        self._code = code
        self._failures = failures
        self.calls: dict[str, int] = {}

    async def run_case(self, case: EvalCase) -> CaseResult:
        self.calls[case.id] = self.calls.get(case.id, 0) + 1
        if self.calls[case.id] <= self._failures:
            return CaseResult(case_id=case.id, error=self._code)
        return _answer(case.id)


async def test_a_case_that_failed_because_the_model_was_down_is_run_again_after_the_wait() -> None:
    cases = [_case("a-one")]
    pipeline = FlakyPipeline("llm_unavailable", failures=2)
    sleeps: list[float] = []

    async def fake_sleep(seconds: float) -> None:
        sleeps.append(seconds)

    outcome = await run_cases(
        cases, pipeline, NullJudge(), retries=2, retry_wait_seconds=65.0, sleep=fake_sleep
    )

    [item] = outcome.cases
    assert item.result.error is None
    assert item.attempts == 3
    assert sleeps == [65.0, 65.0]
    assert outcome.aborted is None


async def test_the_error_stays_when_every_attempt_failed() -> None:
    pipeline = FlakyPipeline("llm_timeout", failures=99)

    async def no_sleep(seconds: float) -> None:
        return None

    outcome = await run_cases(
        [_case("a-one")], pipeline, NullJudge(), retries=2, abort_after=5, sleep=no_sleep
    )

    [item] = outcome.cases
    assert item.result.error == "llm_timeout"
    assert item.attempts == 3
    assert outcome.aggregates["error_rate"] == 1.0


async def test_an_error_that_is_not_the_model_being_down_is_not_retried() -> None:
    pipeline = FlakyPipeline("internal_error", failures=99)

    async def no_sleep(seconds: float) -> None:
        raise AssertionError("must not wait")

    outcome = await run_cases([_case("a-one")], pipeline, NullJudge(), sleep=no_sleep)

    assert pipeline.calls == {"a-one": 1}
    assert outcome.cases[0].attempts == 1


async def test_the_run_stops_after_several_cases_in_a_row_fail_because_the_model_is_down() -> None:
    cases = [_case(f"a-{n}") for n in range(6)]
    pipeline = FlakyPipeline("llm_unavailable", failures=99)

    async def no_sleep(seconds: float) -> None:
        return None

    outcome = await run_cases(
        cases, pipeline, NullJudge(), retries=1, abort_after=3, sleep=no_sleep
    )

    assert len(outcome.cases) == 3
    assert outcome.aborted is not None
    assert "3 cases in a row" in outcome.aborted
    assert "3 case(s) not run" in outcome.aborted


async def test_a_good_case_resets_the_count_of_failures_in_a_row() -> None:
    class Alternating:
        def __init__(self) -> None:
            self.n = 0

        async def run_case(self, case: EvalCase) -> CaseResult:
            self.n += 1
            if self.n % 2:
                return CaseResult(case_id=case.id, error="llm_unavailable")
            return _answer(case.id)

    cases = [_case(f"a-{n}") for n in range(4)]

    async def no_sleep(seconds: float) -> None:
        return None

    outcome = await run_cases(
        cases, Alternating(), NullJudge(), retries=0, abort_after=2, sleep=no_sleep
    )

    assert len(outcome.cases) == 4
    assert outcome.aborted is None


class HalfBrokenJudge:
    name = "half"

    async def faithfulness(
        self, *, question: str, answer: str, contexts: Sequence[str]
    ) -> float | None:
        return 0.9

    async def relevance(self, *, question: str, answer: str) -> float | None:
        return None


async def test_judge_coverage_is_the_share_of_answers_with_both_scores() -> None:
    cases = [_case("a-one"), _case("a-two")]
    pipeline = ScriptedPipeline({c.id: _answer(c.id) for c in cases})

    async def no_sleep(seconds: float) -> None:
        return None

    full = await run_cases(cases, pipeline, ScriptedJudge(), sleep=no_sleep)
    half = await run_cases(cases, pipeline, HalfBrokenJudge(), sleep=no_sleep)
    unjudged = await run_cases(cases, pipeline, NullJudge(), sleep=no_sleep)

    assert full.aggregates["judge_coverage"] == 1.0
    assert half.aggregates["judge_coverage"] == 0.0
    assert "judge_coverage" not in unjudged.aggregates


async def test_leak_evidence_of_a_failed_attempt_is_kept_when_the_retry_comes_back_clean() -> None:
    case = _case(
        "leaky", allowedFolders=["public"], expectedDocument=None, expectedPage=None, mustContain=[]
    )

    class LeakThenFail:
        def __init__(self) -> None:
            self.calls = 0

        async def run_case(self, case: EvalCase) -> CaseResult:
            self.calls += 1
            if self.calls == 1:
                return CaseResult(
                    case_id=case.id, error="llm_timeout", sent_to_model=f"{LEAVE.marker} inside"
                )
            return CaseResult(case_id=case.id, answer="fine", flags=("no_relevant_chunks",))

    async def no_sleep(seconds: float) -> None:
        return None

    outcome = await run_cases([case], LeakThenFail(), NullJudge(), sleep=no_sleep)

    [item] = outcome.cases
    assert item.result.error is None
    assert item.score.leaked
    assert outcome.aggregates["permission_leakage"] == 1.0


class FlakyJudge:
    """Fails the first time it is asked about each answer, as a rate-limited free tier does."""

    name = "flaky"

    def __init__(self) -> None:
        self.faithfulness_calls = 0
        self.relevance_calls = 0

    async def faithfulness(
        self, *, question: str, answer: str, contexts: Sequence[str]
    ) -> float | None:
        self.faithfulness_calls += 1
        return None if self.faithfulness_calls == 1 else 0.9

    async def relevance(self, *, question: str, answer: str) -> float | None:
        self.relevance_calls += 1
        return 0.8


async def test_a_judge_score_that_comes_back_empty_is_asked_for_again_after_the_wait() -> None:
    case = _case("judged-twice")
    pipeline = ScriptedPipeline({case.id: _answer(case.id)})
    waits: list[float] = []

    async def record_sleep(seconds: float) -> None:
        waits.append(seconds)

    judge = FlakyJudge()
    outcome = await run_cases([case], pipeline, judge, retry_wait_seconds=65.0, sleep=record_sleep)

    [item] = outcome.cases
    assert (item.score.faithfulness, item.score.answer_relevance) == (0.9, 0.8)
    assert outcome.aggregates["judge_coverage"] == 1.0
    assert waits == [65.0]
    assert (judge.faithfulness_calls, judge.relevance_calls) == (2, 1)  # only the empty one repeats


async def test_a_judge_that_keeps_failing_is_not_asked_more_than_judge_retries_times() -> None:
    case = _case("judged-never")
    pipeline = ScriptedPipeline({case.id: _answer(case.id)})
    waits: list[float] = []

    async def record_sleep(seconds: float) -> None:
        waits.append(seconds)

    outcome = await run_cases(
        [case], pipeline, HalfBrokenJudge(), judge_retries=2, sleep=record_sleep
    )

    assert outcome.aggregates["judge_coverage"] == 0.0
    assert len(waits) == 2
