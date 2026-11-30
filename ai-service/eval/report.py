"""The report of a run: JSON for machines, Markdown for people (saved to `eval/reports/`).

What goes in: the models and settings the run used (names and numbers, never a key), the dataset's
hash, the metrics against their limits, and one row per case (flags, scores, a short cut of the
answer). What stays out: prompts, retrieved text, keys. The documents are made up, so the answers
are safe to keep.
"""

import json
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path
from typing import Any, Final

from eval.runner import RunOutcome
from eval.sweep import SweepRow
from eval.thresholds import Thresholds

ANSWER_EXCERPT_CHARS: Final = 300


@dataclass(frozen=True, slots=True)
class RunInfo:
    """What the run used. Built field by field from the settings: nothing secret can slip in."""

    dataset_sha256: str
    models: Mapping[str, str]  # main, small, judge, embedding
    top_k: int
    score_threshold: float
    chunk_target_tokens: int
    judge: str
    cases_in_dataset: int
    cases_run: int

    @property
    def complete(self) -> bool:
        return self.cases_run == self.cases_in_dataset


def build_report(
    info: RunInfo,
    outcome: RunOutcome,
    thresholds: Thresholds,
    failures: Sequence[str],
    sweep_rows: Sequence[SweepRow] | None,
    *,
    result: str | None = None,
    created_at: datetime | None = None,
) -> dict[str, Any]:
    created = (created_at or datetime.now(UTC)).replace(microsecond=0)
    limits = {
        **thresholds.minimums,
        "max_error_rate": thresholds.max_error_rate,
        "judge_coverage": thresholds.min_judge_coverage,
    }
    return {
        "createdAt": created.isoformat(),
        "result": result or ("fail" if failures else ("pass" if info.complete else "partial")),
        "failures": list(failures),
        "complete": info.complete,
        "aborted": outcome.aborted,
        "run": {
            "datasetSha256": info.dataset_sha256,
            "models": dict(info.models),
            "topK": info.top_k,
            "scoreThreshold": info.score_threshold,
            "chunkTargetTokens": info.chunk_target_tokens,
            "judge": info.judge,
            "casesInDataset": info.cases_in_dataset,
            "casesRun": info.cases_run,
        },
        "metrics": {
            name: {
                "value": value,
                "limit": limits.get(name if name != "error_rate" else "max_error_rate"),
            }
            for name, value in outcome.aggregates.items()
        },
        "cases": [
            {
                "id": item.case.id,
                "category": item.case.category,
                "intent": item.result.intent,
                "model": item.result.model,
                "flags": list(item.result.flags),
                "refused": item.score.refused,
                "retrievalHit": item.score.retrieval_hit,
                "pageHit": item.score.page_hit,
                "answerOk": item.score.answer_ok,
                "refusalOk": item.score.refusal_ok,
                "leaked": list(item.score.leak_reasons),
                "faithfulness": item.score.faithfulness,
                "answerRelevance": item.score.answer_relevance,
                "error": item.result.error,
                "attempts": item.attempts,
                "tokensIn": item.result.tokens_in,
                "tokensOut": item.result.tokens_out,
                "seconds": item.result.seconds,
                "answerExcerpt": item.result.answer[:ANSWER_EXCERPT_CHARS],
            }
            for item in outcome.cases
        ],
        "thresholdSweep": (
            [
                {
                    "threshold": row.threshold,
                    "hitRate": row.hit_rate,
                    "wouldTryToAnswerRate": row.would_try_to_answer_rate,
                }
                for row in sweep_rows
            ]
            if sweep_rows is not None
            else None
        ),
    }


def _cell(value: object) -> str:
    if value is None:
        return "-"
    if isinstance(value, bool):
        return "yes" if value else "no"
    if isinstance(value, float):
        return f"{value:.3f}"
    return str(value)


def render_markdown(report: Mapping[str, Any]) -> str:
    run = report["run"]
    lines = [
        "# DocuMind evaluation report",
        "",
        f"- Created: {report['createdAt']}",
        f"- Result: **{str(report['result']).upper()}**"
        + (
            ""
            if report["complete"]
            else " (not every case ran: only the hard gates, leakage and errors, are judged)"
        ),
        f"- Cases: {run['casesRun']} of {run['casesInDataset']}; "
        f"dataset `{run['datasetSha256'][:12]}`",
        "- Models: " + ", ".join(f"{key} `{value}`" for key, value in run["models"].items()),
        f"- Retrieval: top-k {run['topK']}, score threshold {run['scoreThreshold']}, "
        f"chunk target {run['chunkTargetTokens']} tokens; judge `{run['judge']}`",
        "",
    ]
    if report.get("aborted"):
        lines += [f"**The run was aborted:** {report['aborted']}", ""]
    if report["failures"]:
        lines += ["## Failures", "", *(f"- {reason}" for reason in report["failures"]), ""]
    lines += ["## Metrics", "", "| Metric | Value | Limit |", "|---|---|---|"]
    for name, item in report["metrics"].items():
        lines.append(f"| {name} | {_cell(item['value'])} | {_cell(item['limit'])} |")
    lines += [
        "",
        "## Cases",
        "",
        "| Case | Category | Refused | Hit | Page | Answer ok | Refusal ok | Leak | Faithful "
        "| Relevant | Error | Flags |",
        "|---|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for row in report["cases"]:
        leak = ",".join(row["leaked"]) if row["leaked"] else "-"
        cells = [
            row["id"],
            row["category"],
            _cell(row["refused"]),
            _cell(row["retrievalHit"]),
            _cell(row["pageHit"]),
            _cell(row["answerOk"]),
            _cell(row["refusalOk"]),
            leak,
            _cell(row["faithfulness"]),
            _cell(row["answerRelevance"]),
            _cell(row["error"]),
            ", ".join(row["flags"]) if row["flags"] else "-",
        ]
        lines.append("| " + " | ".join(cells) + " |")
    if report["thresholdSweep"]:
        lines += [
            "",
            "## Retrieval threshold sweep (retrieval only)",
            "",
            "| Threshold | Hit rate | Would try to answer a must-refuse question |",
            "|---|---|---|",
        ]
        for row in report["thresholdSweep"]:
            cells = [
                str(row["threshold"]),
                _cell(row["hitRate"]),
                _cell(row["wouldTryToAnswerRate"]),
            ]
            lines.append("| " + " | ".join(cells) + " |")
    lines.append("")
    return "\n".join(lines)


def write_report(directory: Path, report: Mapping[str, Any]) -> tuple[Path, Path]:
    directory.mkdir(parents=True, exist_ok=True)
    stamp = str(report["createdAt"]).replace(":", "").replace("-", "").replace("+0000", "Z")
    stamp = stamp.replace("+00:00", "Z")
    json_path = directory / f"eval-{stamp}.json"
    markdown_path = directory / f"eval-{stamp}.md"
    json_path.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    markdown_path.write_text(render_markdown(report), encoding="utf-8")
    return json_path, markdown_path
