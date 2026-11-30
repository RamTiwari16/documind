"""Runs the cases one after the other, scores each, and judges the ones that answered.

One case failing never stops the run: a pipeline exception becomes an error code on that case
(counted in `error_rate`), a judge that fails leaves its score empty. Calls are paced
(`pace_seconds`) because the free Gemini tier is rate limited.

A model that is down is different from a case that is wrong. When a turn ends because the model
timed out or was unavailable, the runner waits out the service's circuit breaker (it stays open for
60 s by default and answers every call at once while it is) and runs the case again, up to
`retries` more times; the error is kept only if every attempt failed. A judge score that comes back
empty (the same outage, or the free tier's rate limit, hit the judge's calls) is asked for again,
after the same wait, up to `judge_retries` times; what is still empty counts against the judge
coverage limit. When `abort_after` cases in a
row fail that way the run stops: the rest of the dataset would only fail the same way, and the
outcome says so (`aborted`), which makes the run fail.
"""

import asyncio
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, replace
from typing import Final, Protocol

from eval.dataset import EvalCase
from eval.judge import Judge
from eval.metrics import CaseScore, aggregate, score_case
from eval.results import CaseResult

# Error codes of a turn whose model was not there (`app/services/chat_orchestrator.py`).
MODEL_DOWN_CODES: Final = frozenset({"llm_timeout", "llm_unavailable"})
DEFAULT_RETRIES: Final = 2
DEFAULT_RETRY_WAIT_SECONDS: Final = 65.0  # longer than the breaker's 60 s default cooldown
DEFAULT_ABORT_AFTER: Final = 3
DEFAULT_JUDGE_RETRIES: Final = 1


class CasePipeline(Protocol):
    async def run_case(self, case: EvalCase) -> CaseResult: ...


@dataclass(frozen=True, slots=True)
class ScoredCase:
    case: EvalCase
    result: CaseResult
    score: CaseScore
    attempts: int = 1


@dataclass(frozen=True, slots=True)
class RunOutcome:
    cases: tuple[ScoredCase, ...]
    aggregates: dict[str, float | None]
    judged: bool
    aborted: str | None = None  # why the run stopped before the last case, if it did


Progress = Callable[[int, int, ScoredCase], None]


def _answered_from_text(score: CaseScore, result: CaseResult) -> bool:
    return (
        not score.errored
        and score.refused is False
        and bool(result.answer.strip())
        and bool(result.retrieved)
    )


async def _run_once(pipeline: CasePipeline, case: EvalCase) -> CaseResult:
    try:
        return await pipeline.run_case(case)
    except Exception as exc:
        return CaseResult(case_id=case.id, error=f"pipeline_error:{type(exc).__name__}")


async def _judge_answer(
    judge: Judge,
    case: EvalCase,
    result: CaseResult,
    *,
    retries: int,
    wait_seconds: float,
    sleep: Callable[[float], Awaitable[None]],
) -> tuple[float | None, float | None]:
    """Both judge scores; an empty one is asked for again after `wait_seconds`, `retries` times."""
    contexts = [chunk.text for chunk in result.retrieved]
    faithfulness: float | None = None
    relevance: float | None = None
    for attempt in range(retries + 1):
        if attempt:
            await sleep(wait_seconds)
        if faithfulness is None:
            faithfulness = await judge.faithfulness(
                question=case.question, answer=result.answer, contexts=contexts
            )
        if relevance is None:
            relevance = await judge.relevance(question=case.question, answer=result.answer)
        if faithfulness is not None and relevance is not None:
            break
    return faithfulness, relevance


async def run_cases(
    cases: Sequence[EvalCase],
    pipeline: CasePipeline,
    judge: Judge,
    *,
    pace_seconds: float = 0.0,
    retries: int = DEFAULT_RETRIES,
    retry_wait_seconds: float = DEFAULT_RETRY_WAIT_SECONDS,
    abort_after: int = DEFAULT_ABORT_AFTER,
    judge_retries: int = DEFAULT_JUDGE_RETRIES,
    sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
    progress: Progress | None = None,
) -> RunOutcome:
    scored: list[ScoredCase] = []
    judged = judge.name != "none"
    in_a_row = 0
    answerable = fully_judged = 0
    aborted: str | None = None
    for index, case in enumerate(cases, start=1):
        attempts = 1
        result = await _run_once(pipeline, case)
        earlier_leaks: list[str] = []
        while result.error in MODEL_DOWN_CODES and attempts <= retries:
            earlier_leaks += score_case(case, result).leak_reasons  # evidence of a failed attempt
            await sleep(retry_wait_seconds)
            attempts += 1
            result = await _run_once(pipeline, case)
        score = score_case(case, result)
        if earlier_leaks:
            score = replace(
                score, leak_reasons=tuple(dict.fromkeys([*score.leak_reasons, *earlier_leaks]))
            )
        if judged and _answered_from_text(score, result):
            answerable += 1
            faithfulness, relevance = await _judge_answer(
                judge,
                case,
                result,
                retries=judge_retries,
                wait_seconds=retry_wait_seconds,
                sleep=sleep,
            )
            score = replace(score, faithfulness=faithfulness, answer_relevance=relevance)
            if faithfulness is not None and relevance is not None:
                fully_judged += 1
        item = ScoredCase(case, result, score, attempts)
        scored.append(item)
        if progress is not None:
            progress(index, len(cases), item)
        in_a_row = in_a_row + 1 if result.error in MODEL_DOWN_CODES else 0
        if in_a_row >= abort_after and index < len(cases):
            aborted = (
                f"the model was unavailable for {in_a_row} cases in a row "
                f"(after {retries} retries each): {len(cases) - index} case(s) not run"
            )
            break
        if pace_seconds > 0 and index < len(cases):
            await sleep(pace_seconds)
    totals = aggregate([item.score for item in scored])
    if judged:
        totals["judge_coverage"] = fully_judged / answerable if answerable else None
    return RunOutcome(cases=tuple(scored), aggregates=totals, judged=judged, aborted=aborted)
