import pytest

from eval import thresholds
from eval.thresholds import Thresholds, ThresholdsError, parse_thresholds, verdict

VALID = """
retrieval_hit_rate: 0.8
page_hit_rate: 0.5
answer_contains_rate: 0.75
refusal_accuracy: 0.85
faithfulness: 0.7
answer_relevance: 0.7
max_error_rate: 0.1
min_judge_coverage: 0.8
permission_leakage: 0
"""

GOOD: dict[str, float | None] = {
    "retrieval_hit_rate": 0.95,
    "page_hit_rate": 0.9,
    "answer_contains_rate": 0.9,
    "refusal_accuracy": 0.95,
    "faithfulness": 0.9,
    "answer_relevance": 0.9,
    "error_rate": 0.0,
    "judge_coverage": 1.0,
    "permission_leakage": 0.0,
}


def _limits() -> Thresholds:
    return parse_thresholds(VALID)


def test_the_shipped_thresholds_file_loads() -> None:
    assert thresholds.load_thresholds().minimums["retrieval_hit_rate"] > 0


def test_a_passing_run_has_no_failures() -> None:
    assert verdict(_limits(), GOOD, judged=True) == []


def test_a_metric_below_its_limit_fails_and_is_named() -> None:
    failures = verdict(_limits(), {**GOOD, "refusal_accuracy": 0.5}, judged=True)

    assert len(failures) == 1
    assert "refusal_accuracy" in failures[0]


def test_any_permission_leakage_fails_even_when_every_other_metric_passes() -> None:
    failures = verdict(_limits(), {**GOOD, "permission_leakage": 1.0}, judged=True)

    assert any("permission_leakage" in reason for reason in failures)


def test_a_metric_that_could_not_be_scored_fails_instead_of_being_skipped() -> None:
    failures = verdict(_limits(), {**GOOD, "retrieval_hit_rate": None}, judged=True)

    assert any("retrieval_hit_rate" in reason for reason in failures)


def test_the_judge_metrics_may_be_skipped_only_when_the_run_was_not_judged() -> None:
    unscored = {**GOOD, "faithfulness": None, "answer_relevance": None}

    assert verdict(_limits(), unscored, judged=False) == []
    assert len(verdict(_limits(), unscored, judged=True)) == 2


def test_too_many_errors_fail_the_run() -> None:
    failures = verdict(_limits(), {**GOOD, "error_rate": 0.5}, judged=True)

    assert any("error_rate" in reason for reason in failures)


def test_a_partial_run_is_judged_only_on_leakage_and_errors() -> None:
    poor = {**GOOD, "retrieval_hit_rate": 0.0}

    assert verdict(_limits(), poor, judged=True, complete=False) == []
    assert verdict(_limits(), {**poor, "permission_leakage": 2.0}, judged=True, complete=False)


@pytest.mark.parametrize(
    "text",
    [
        VALID.replace("permission_leakage: 0", "permission_leakage: 1"),
        VALID + "surprise: 1\n",
        VALID.replace("faithfulness: 0.7\n", ""),
        VALID.replace("0.75", "high"),
        VALID.replace("0.75", "1.5"),
        "- not a mapping",
    ],
)
def test_a_bad_thresholds_file_is_rejected(text: str) -> None:
    with pytest.raises(ThresholdsError):
        parse_thresholds(text)


def test_a_judge_that_scored_too_few_answers_fails_a_judged_run() -> None:
    failures = verdict(_limits(), {**GOOD, "judge_coverage": 0.5}, judged=True)

    assert any("judge scored too few" in reason for reason in failures)
    assert verdict(_limits(), {**GOOD, "judge_coverage": None}, judged=True)
    assert verdict(_limits(), {**GOOD, "judge_coverage": 0.0}, judged=False) == []
