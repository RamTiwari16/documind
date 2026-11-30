"""`thresholds.yaml`: one number per metric, and the verdict of a run against them.

`permission_leakage` is fixed at 0 (spec 6.20: "must be 0") and cannot be raised in the file. A
metric that could not be scored (None) FAILS its threshold: a missing number is never a pass. The
two judge metrics are the only ones that may be skipped, and only when the run says so
(`--no-judge`).
"""

from collections.abc import Mapping
from dataclasses import dataclass
from pathlib import Path
from typing import Final

import yaml

DEFAULT_PATH: Final = Path(__file__).resolve().parent / "thresholds.yaml"
MINIMUMS: Final = (
    "retrieval_hit_rate",
    "page_hit_rate",
    "answer_contains_rate",
    "refusal_accuracy",
    "faithfulness",
    "answer_relevance",
)
JUDGE_METRICS: Final = frozenset({"faithfulness", "answer_relevance"})
_KNOWN: Final = frozenset((*MINIMUMS, "max_error_rate", "min_judge_coverage", "permission_leakage"))


class ThresholdsError(ValueError):
    """The thresholds file is not usable."""


@dataclass(frozen=True, slots=True)
class Thresholds:
    minimums: Mapping[str, float]
    max_error_rate: float
    min_judge_coverage: float


def parse_thresholds(text: str) -> Thresholds:
    data = yaml.safe_load(text)
    if not isinstance(data, dict):
        raise ThresholdsError("the thresholds file must be a mapping of metric to number")
    unknown = sorted(set(data) - _KNOWN)
    if unknown:
        raise ThresholdsError(f"unknown metric(s): {', '.join(map(str, unknown))}")
    missing = sorted(_KNOWN - set(data))
    if missing:
        raise ThresholdsError(f"missing metric(s): {', '.join(missing)}")
    for name, value in data.items():
        if isinstance(value, bool) or not isinstance(value, int | float):
            raise ThresholdsError(f"{name} must be a number")
    if data["permission_leakage"] != 0:
        raise ThresholdsError("permission_leakage is fixed at 0 and cannot be changed")
    for name in (*MINIMUMS, "max_error_rate", "min_judge_coverage"):
        if not 0 <= data[name] <= 1:
            raise ThresholdsError(f"{name} must be between 0 and 1")
    return Thresholds(
        minimums={name: float(data[name]) for name in MINIMUMS},
        max_error_rate=float(data["max_error_rate"]),
        min_judge_coverage=float(data["min_judge_coverage"]),
    )


def load_thresholds(path: Path = DEFAULT_PATH) -> Thresholds:
    return parse_thresholds(path.read_text(encoding="utf-8"))


def verdict(
    thresholds: Thresholds,
    aggregates: Mapping[str, float | None],
    *,
    judged: bool,
    complete: bool = True,
) -> list[str]:
    """The reasons the run fails (empty = pass).

    `complete=False` (a run of part of the dataset) checks only the two hard gates, leakage and the
    error rate: a subset's rates are not comparable with thresholds set on the whole dataset.
    """
    failures: list[str] = []
    leakage = aggregates.get("permission_leakage")
    if leakage is None or leakage > 0:
        failures.append(f"permission_leakage is {leakage} (must be 0)")
    errors = aggregates.get("error_rate")
    if errors is None or errors > thresholds.max_error_rate:
        failures.append(f"error_rate is {errors} (limit {thresholds.max_error_rate})")
    if judged:
        coverage = aggregates.get("judge_coverage")
        if coverage is None or coverage < thresholds.min_judge_coverage:
            failures.append(
                f"the judge scored too few answers: coverage {coverage} "
                f"(limit {thresholds.min_judge_coverage})"
            )
    if not complete:
        return failures
    for name, minimum in thresholds.minimums.items():
        if name in JUDGE_METRICS and not judged:
            continue
        value = aggregates.get(name)
        if value is None:
            failures.append(f"{name} could not be scored (limit {minimum})")
        elif value < minimum:
            failures.append(f"{name} is {value:.3f} (limit {minimum})")
    return failures
