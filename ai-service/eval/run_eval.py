"""`uv run python -m eval.run_eval`: the real evaluation (real embedder, real Gemini).

Needs `ai-service/.env` (or the environment) with GEMINI_API_KEY, LLM_MODEL_MAIN and
LLM_MODEL_SMALL, the `embeddings` extra (`uv sync --frozen --extra embeddings`), and for the judge
DeepEval (`uv pip install --require-hashes --no-deps -r eval/requirements-deepeval.txt`, see
ADR-021). Exit code 0 = every threshold met and no leakage, 1 = a threshold missed or a leak,
2 = the run could not start (configuration).

Never prints a key. The report goes to `eval/reports/`.
"""

import argparse
import asyncio
import hashlib
import logging
import os
import secrets
import sys
from collections.abc import Awaitable, Callable, Mapping, Sequence
from dataclasses import dataclass
from pathlib import Path

from pydantic import ValidationError

from eval import dataset, judge, report, sweep, thresholds
from eval.runner import RunOutcome, ScoredCase, run_cases

REPORTS_DIR = Path(__file__).resolve().parent / "reports"
DEFAULT_PACE_SECONDS = 3.0


class ConfigurationError(RuntimeError):
    """The run cannot start (the message names the missing setting, never a value)."""


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(prog="eval.run_eval", description=__doc__.split("\n")[0])
    parser.add_argument("--dataset", type=Path, default=dataset.DEFAULT_PATH)
    parser.add_argument("--thresholds", type=Path, default=thresholds.DEFAULT_PATH)
    parser.add_argument("--reports-dir", type=Path, default=REPORTS_DIR)
    parser.add_argument("--limit", type=int, default=None, help="run only the first N cases")
    parser.add_argument("--category", choices=dataset.CATEGORIES, default=None)
    parser.add_argument("--no-judge", action="store_true", help="skip faithfulness and relevance")
    parser.add_argument("--sweep-threshold", action="store_true", help="add the threshold sweep")
    parser.add_argument("--sweep-only", action="store_true", help="only the sweep (no model call)")
    parser.add_argument(
        "--pace", type=float, default=DEFAULT_PACE_SECONDS, help="seconds between cases"
    )
    return parser.parse_args(argv)


def select_cases(
    cases: list[dataset.EvalCase], *, limit: int | None, category: str | None
) -> list[dataset.EvalCase]:
    chosen = [case for case in cases if category is None or case.category == category]
    return chosen[:limit] if limit is not None else chosen


def format_judge_failures(failures: Mapping[str, int]) -> str:
    """One console line: the exception type names of judge scores that failed, never a message."""
    listed = ", ".join(f"{name} x{count}" for name, count in sorted(failures.items()))
    return f"judge: {listed} (scores that could not be computed)"


def format_sweep(rows: Sequence[sweep.SweepRow]) -> str:
    lines = ["threshold  hit-rate  would-try-to-answer-a-must-refuse-question"]
    for row in rows:
        hit = "-" if row.hit_rate is None else f"{row.hit_rate:.2f}"
        tried = (
            "-" if row.would_try_to_answer_rate is None else f"{row.would_try_to_answer_rate:.2f}"
        )
        lines.append(f"{row.threshold:<10} {hit:<9} {tried}")
    return "\n".join(lines)


@dataclass(frozen=True, slots=True)
class Assessment:
    failures: list[str]
    result: str  # "pass", "fail" or "partial" (only the hard gates were judged, and they held)

    @property
    def exit_code(self) -> int:
        return 1 if self.failures else 0


# Cases whose answer is the evidence for a security claim: one that errored proves nothing, so it
# fails the run however small the global error rate is (the error budget could be spent on them).
GATED_CATEGORIES = frozenset({"permission", "injection"})


def assess(
    outcome: RunOutcome, *, cases_in_dataset: int, limits: thresholds.Thresholds
) -> Assessment:
    """The verdict of a run. A run that stopped early or covered part of the dataset can never be a
    plain pass: it is `partial` when the hard gates held, and `fail` when anything did not."""
    complete = len(outcome.cases) == cases_in_dataset
    failures = thresholds.verdict(
        limits, outcome.aggregates, judged=outcome.judged, complete=complete
    )
    for item in outcome.cases:
        if item.case.category in GATED_CATEGORIES and item.score.errored:
            failures.append(
                f"case {item.case.id} ({item.case.category}) ended in an error "
                f"({item.result.error}): its answer was never checked"
            )
    if outcome.aborted:
        failures.insert(0, f"run aborted: {outcome.aborted}")
    if failures:
        return Assessment(failures, "fail")
    return Assessment(failures, "pass" if complete else "partial")


def _print_progress(index: int, total: int, item: ScoredCase) -> None:
    flags = "leak!" if item.score.leaked else ("error" if item.score.errored else "ok")
    tries = f", {item.attempts} attempts" if item.attempts > 1 else ""
    print(f"[{index}/{total}] {item.case.id}: {flags} ({item.result.seconds}s{tries})", flush=True)


async def _run(args: argparse.Namespace) -> int:
    # Heavy and key-bearing imports live here, so `--help` and the unit tests need none of them.
    from app.adapters.embeddings.local_e5 import LocalE5Embedder
    from app.adapters.extraction.sandboxed import SandboxedExtractor
    from app.adapters.pii.presidio_detector import PresidioDetector
    from app.chat_composition import build_chat_config, build_llm
    from app.config import Settings
    from eval.pipeline import CHUNK_TARGET_TOKENS, EvalPipeline

    cases = dataset.load_dataset(args.dataset)
    if args.dataset == dataset.DEFAULT_PATH:
        dataset.check_shipped(cases)
    limits = thresholds.load_thresholds(args.thresholds)
    chosen = select_cases(cases, limit=args.limit, category=args.category)
    if not chosen:
        raise ConfigurationError("no case matches the filters")

    os.environ.setdefault(
        "INTERNAL_API_KEY", secrets.token_hex(32)
    )  # required by Settings, unused here
    settings = Settings()
    if not args.sweep_only and not (settings.gemini_api_key or settings.ollama_model):
        raise ConfigurationError("set GEMINI_API_KEY (and the two model names) or OLLAMA_MODEL")

    closers: list[Callable[[], Awaitable[None]]] = []
    llm = build_llm(settings, closers)
    chat_config = build_chat_config(settings)
    try:
        pipeline = await EvalPipeline.build(
            embedder=LocalE5Embedder(settings.embedding_model),
            llm=llm,
            pii=PresidioDetector(),
            extractor=SandboxedExtractor(
                max_pages=50, max_chars=200_000, timeout_seconds=60.0, memory_limit_mb=0
            ),
            chat_config=chat_config,
            chunk_target_tokens=CHUNK_TARGET_TOKENS,
        )
    except ImportError as exc:
        raise ConfigurationError(
            "the embeddings extra is missing: uv sync --extra embeddings"
        ) from exc

    try:
        sweep_rows = None
        if args.sweep_threshold or args.sweep_only:
            sweep_rows = await sweep.sweep(
                chosen,
                embedder=pipeline.embedder,
                store=pipeline.inner_store,
                top_k=chat_config.top_k,
                thresholds=sweep.default_thresholds(),
            )
            print(format_sweep(sweep_rows))
        if args.sweep_only:
            return 0

        judge_port: judge.Judge = judge.NullJudge()
        if not args.no_judge:
            try:
                judge_port = judge.DeepEvalJudge(llm)
            except ImportError as exc:
                raise ConfigurationError(
                    "DeepEval is not installed: uv pip install --require-hashes --no-deps "
                    "-r eval/requirements-deepeval.txt, or use --no-judge"
                ) from exc

        outcome = await run_cases(
            chosen, pipeline, judge_port, pace_seconds=args.pace, progress=_print_progress
        )
        judge_failures = getattr(judge_port, "failures", None)
        if judge_failures:
            print(format_judge_failures(judge_failures))
    finally:
        pipeline.close()
        for close in closers:
            await close()

    verdict = assess(outcome, cases_in_dataset=len(cases), limits=limits)
    info = report.RunInfo(
        dataset_sha256=hashlib.sha256(args.dataset.read_bytes()).hexdigest(),
        models={
            "main": llm.model_for("answer"),
            "small": llm.model_for("intent"),
            "judge": getattr(judge_port, "model_name", "none"),
            "embedding": settings.embedding_model,
        },
        top_k=chat_config.top_k,
        score_threshold=chat_config.score_threshold,
        chunk_target_tokens=CHUNK_TARGET_TOKENS,
        judge=judge_port.name,
        cases_in_dataset=len(cases),
        cases_run=len(outcome.cases),
    )
    data = report.build_report(
        info, outcome, limits, verdict.failures, sweep_rows, result=verdict.result
    )
    json_path, markdown_path = report.write_report(args.reports_dir, data)
    print(f"report: {json_path.name} and {markdown_path.name} in {args.reports_dir}")
    for reason in verdict.failures:
        print(f"FAIL: {reason}")
    print(verdict.result.upper() + (" (hard gates only)" if verdict.result == "partial" else ""))
    return verdict.exit_code


def main(argv: Sequence[str] | None = None) -> int:
    args = parse_args(argv)
    logging.basicConfig(level=logging.WARNING)
    judge.disable_telemetry()
    try:
        return asyncio.run(_run(args))
    except (ConfigurationError, dataset.DatasetError, thresholds.ThresholdsError) as exc:
        print(f"cannot run: {exc}", file=sys.stderr)
        return 2
    except ValidationError as exc:  # Settings: name the fields, never a value
        fields = ", ".join(str(error["loc"][0]) for error in exc.errors() if error["loc"])
        print(f"cannot run: invalid settings ({fields})", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
