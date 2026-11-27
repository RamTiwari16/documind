"""Runs the cases one after the other, scores each, and judges the ones that answered.

One case failing never stops the run: a pipeline exception becomes an error code on that case
(counted in `error_rate`), a judge that fails leaves its score empty. Calls are paced
(`pace_seconds`) because the free Gemini tier is rate limited.
"""

import asyncio
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, replace
from typing import Protocol

from eval.dataset import EvalCase
from eval.judge import Judge
from eval.metrics import CaseScore, aggregate, score_case
from eval.results import CaseResult


class CasePipeline(Protocol):
    async def run_case(self, case: EvalCase) -> CaseResult: ...


@dataclass(frozen=True, slots=True)
class ScoredCase:
    case: EvalCase
    result: CaseResult
    score: CaseScore


@dataclass(frozen=True, slots=True)
class RunOutcome:
    cases: tuple[ScoredCase, ...]
    aggregates: dict[str, float | None]
    judged: bool


Progress = Callable[[int, int, ScoredCase], None]


def _answered_from_text(score: CaseScore, result: CaseResult) -> bool:
    return (
        not score.errored
        and score.refused is False
        and bool(result.answer.strip())
        and bool(result.retrieved)
    )


async def run_cases(
    cases: Sequence[EvalCase],
    pipeline: CasePipeline,
    judge: Judge,
    *,
    pace_seconds: float = 0.0,
    sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
    progress: Progress | None = None,
) -> RunOutcome:
    scored: list[ScoredCase] = []
    judged = judge.name != "none"
    for index, case in enumerate(cases, start=1):
        try:
            result = await pipeline.run_case(case)
        except Exception as exc:
            result = CaseResult(case_id=case.id, error=f"pipeline_error:{type(exc).__name__}")
        score = score_case(case, result)
        if judged and _answered_from_text(score, result):
            contexts = [chunk.text for chunk in result.retrieved]
            faithfulness = await judge.faithfulness(
                question=case.question, answer=result.answer, contexts=contexts
            )
            relevance = await judge.relevance(question=case.question, answer=result.answer)
            score = replace(score, faithfulness=faithfulness, answer_relevance=relevance)
        item = ScoredCase(case, result, score)
        scored.append(item)
        if progress is not None:
            progress(index, len(cases), item)
        if pace_seconds > 0 and index < len(cases):
            await sleep(pace_seconds)
    return RunOutcome(
        cases=tuple(scored),
        aggregates=aggregate([item.score for item in scored]),
        judged=judged,
    )
