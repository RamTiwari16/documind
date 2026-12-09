import json
import os
import re
import sys
from collections.abc import Iterator
from pathlib import Path
from typing import Any

import pytest
import yaml

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.vectorstore.base import ChunkPoint
from app.adapters.vectorstore.in_memory import InMemoryVectorStore
from eval import corpus, judge, report, run_eval, sweep
from eval.dataset import EvalCase
from eval.metrics import score_case
from eval.results import CaseResult, RetrievedDoc
from eval.runner import RunOutcome, ScoredCase
from eval.thresholds import parse_thresholds

LEAVE = corpus.document("leave-policy.pdf")


@pytest.fixture(autouse=True)
def _keep_the_environment() -> Iterator[None]:
    """Importing DeepEval or running the command changes `os.environ`; later tests must not."""
    before = dict(os.environ)
    yield
    os.environ.clear()
    os.environ.update(before)


def _case(case_id: str = "case-one", **overrides: Any) -> EvalCase:
    base: dict[str, Any] = {
        "id": case_id,
        "category": "normal",
        "question": "How many days of leave?",
        "allowedFolders": ["hr"],
        "expectedDocument": "leave-policy.pdf",
        "mustContain": ["24"],
    }
    base.update(overrides)
    return EvalCase.model_validate(base)


# ---- sweep -----------------------------------------------------------------------------------


async def _store_with(question: str) -> InMemoryVectorStore:
    store = InMemoryVectorStore()
    embedder = FakeEmbedder(dimension=8)
    [vector] = await embedder.embed_passages([question])
    payload = {"documentId": str(LEAVE.id), "folderId": str(corpus.folder("hr").id)}
    await store.upsert([ChunkPoint("p1", vector, payload)])
    return store


async def test_the_sweep_counts_a_hit_while_the_threshold_is_below_the_score() -> None:
    case = _case()
    store = await _store_with(case.question)  # the question's own vector: score 1.0

    rows = await sweep.sweep(
        [case], embedder=FakeEmbedder(dimension=8), store=store, top_k=5, thresholds=[0.5, 1.1]
    )

    assert [row.hit_rate for row in rows] == [1.0, 0.0]


async def test_the_sweep_reports_how_often_a_must_refuse_question_still_gets_chunks() -> None:
    refuse = _case("refuse", mustRefuse=True, mustContain=[], expectedDocument=None)
    store = await _store_with(refuse.question)

    rows = await sweep.sweep(
        [refuse], embedder=FakeEmbedder(dimension=8), store=store, top_k=5, thresholds=[0.5, 1.1]
    )

    assert [row.would_try_to_answer_rate for row in rows] == [1.0, 0.0]
    assert rows[0].hit_rate is None


async def test_the_sweep_skips_follow_ups_because_they_need_the_models_rewrite() -> None:
    follow_up = _case(
        "follow",
        category="follow_up",
        history=[{"role": "user", "content": "hi"}],
    )

    rows = await sweep.sweep(
        [follow_up],
        embedder=FakeEmbedder(dimension=8),
        store=InMemoryVectorStore(),
        top_k=5,
        thresholds=[0.7],
    )

    assert rows[0].hit_rate is None
    assert rows[0].hit_cases == 0


def test_the_default_thresholds_cover_the_current_default_of_the_service() -> None:
    values = sweep.default_thresholds()

    assert 0.78 in values
    assert values == sorted(values)


# ---- report ----------------------------------------------------------------------------------


def _outcome() -> RunOutcome:
    case = _case()
    chunk = RetrievedDoc(
        str(LEAVE.id),
        str(corpus.folder("hr").id),
        LEAVE.file_name,
        1,
        0.9,
        "RETRIEVED-TEXT-SENTINEL",
    )
    result = CaseResult(
        case_id=case.id,
        answer="24 days " + "x" * 600,
        retrieved=(chunk,),
        sent_to_model="PROMPT-SENTINEL",
    )
    scored = ScoredCase(case, result, score_case(case, result))
    return RunOutcome((scored,), {"retrieval_hit_rate": 1.0, "error_rate": 0.0}, judged=False)


def _info() -> report.RunInfo:
    return report.RunInfo(
        dataset_sha256="a" * 64,
        models={"main": "m-main", "small": "m-small", "judge": "none", "embedding": "e5"},
        top_k=6,
        score_threshold=0.78,
        chunk_target_tokens=150,
        judge="none",
        cases_in_dataset=1,
        cases_run=1,
    )


def _limits() -> Any:
    return parse_thresholds(
        "retrieval_hit_rate: 0.8\npage_hit_rate: 0.5\nanswer_contains_rate: 0.7\n"
        "refusal_accuracy: 0.8\nfaithfulness: 0.7\nanswer_relevance: 0.7\n"
        "max_error_rate: 0.1\nmin_judge_coverage: 0.8\npermission_leakage: 0\n"
    )


def test_the_report_names_the_models_and_the_verdict_and_cuts_long_answers() -> None:
    data = report.build_report(_info(), _outcome(), _limits(), [], None)

    assert data["result"] == "pass"
    assert data["complete"] is True
    assert data["run"]["models"]["main"] == "m-main"
    assert len(data["cases"][0]["answerExcerpt"]) == report.ANSWER_EXCERPT_CHARS
    assert data["metrics"]["retrieval_hit_rate"]["limit"] == 0.8
    assert data["metrics"]["error_rate"]["limit"] == 0.1


def test_the_report_never_holds_prompts_or_retrieved_text(tmp_path: Path) -> None:
    data = report.build_report(_info(), _outcome(), _limits(), ["a failure"], None)

    json_path, markdown_path = report.write_report(tmp_path, data)

    for path in (json_path, markdown_path):
        text = path.read_text(encoding="utf-8")
        assert "PROMPT-SENTINEL" not in text
        assert "RETRIEVED-TEXT-SENTINEL" not in text
    assert json.loads(json_path.read_text(encoding="utf-8"))["failures"] == ["a failure"]
    assert "FAIL" in markdown_path.read_text(encoding="utf-8")


def test_a_partial_run_says_so_in_the_markdown() -> None:
    info = _info()
    partial = report.RunInfo(
        dataset_sha256=info.dataset_sha256,
        models=info.models,
        top_k=info.top_k,
        score_threshold=info.score_threshold,
        chunk_target_tokens=info.chunk_target_tokens,
        judge=info.judge,
        cases_in_dataset=29,
        cases_run=3,
    )

    text = report.render_markdown(report.build_report(partial, _outcome(), _limits(), [], None))

    assert "not every case ran" in text
    assert "PARTIAL" in text


def test_an_aborted_run_is_stated_in_the_report_and_the_markdown() -> None:
    outcome = RunOutcome(_outcome().cases, {"error_rate": 0.5}, judged=False, aborted="model down")

    data = report.build_report(_info(), outcome, _limits(), ["run aborted: model down"], None)

    assert data["aborted"] == "model down"
    assert data["cases"][0]["attempts"] == 1
    assert "The run was aborted" in report.render_markdown(data)


def test_the_sweep_table_is_in_the_report() -> None:
    rows = [sweep.SweepRow(0.8, 0.9, 0.1, 10, 10)]

    text = report.render_markdown(report.build_report(_info(), _outcome(), _limits(), [], rows))

    assert "threshold sweep" in text.lower()
    assert "| 0.8 |" in text


# ---- judge -----------------------------------------------------------------------------------


def test_json_is_found_inside_fences_and_sentences() -> None:
    assert judge.extract_json('{"a": 1}') == {"a": 1}
    assert judge.extract_json('```json\n{"a": 1}\n```') == {"a": 1}
    assert judge.extract_json('Here you go: {"a": {"b": 2}} done') == {"a": {"b": 2}}
    with pytest.raises(ValueError, match="no JSON"):
        judge.extract_json("no braces here")


async def test_the_null_judge_scores_nothing() -> None:
    null = judge.NullJudge()

    assert await null.faithfulness(question="q", answer="a", contexts=["c"]) is None
    assert await null.relevance(question="q", answer="a") is None


def test_telemetry_is_switched_off_before_deepeval_is_used(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("DEEPEVAL_TELEMETRY_OPT_OUT", "NO")

    judge.disable_telemetry()

    assert os.environ["DEEPEVAL_TELEMETRY_OPT_OUT"] == "YES"
    assert os.environ["DEEPEVAL_DISABLE_DOTENV"] == "1"


async def test_the_deepeval_model_wrapper_asks_our_client_and_parses_the_schema() -> None:
    pytest.importorskip("deepeval")
    from pydantic import BaseModel

    from app.adapters.llm.fake import FakeLlmClient

    class Verdicts(BaseModel):
        verdicts: list[str]

    client = FakeLlmClient(responder=lambda request: 'Sure: {"verdicts": ["yes", "no"]}')
    model = judge.make_deepeval_model(client)

    parsed = await model.a_generate("judge this", schema=Verdicts)
    plain = await model.a_generate("judge this")

    assert parsed.verdicts == ["yes", "no"]
    assert "verdicts" in plain
    assert client.requests[0].task == "answer"
    assert client.requests[0].temperature == 0.0


# ---- the command and the workflow --------------------------------------------------------------


def test_the_command_line_has_sensible_defaults() -> None:
    args = run_eval.parse_args([])

    assert args.limit is None
    assert args.no_judge is False
    assert args.pace > 0


def test_cases_can_be_limited_and_filtered() -> None:
    cases = [_case("a-one"), _case("a-two", category="summary"), _case("a-three")]

    assert [c.id for c in run_eval.select_cases(cases, limit=1, category=None)] == ["a-one"]
    assert [c.id for c in run_eval.select_cases(cases, limit=None, category="summary")] == ["a-two"]


def test_a_missing_dataset_stops_the_run_with_exit_code_2(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    bad = tmp_path / "bad.jsonl"
    bad.write_text("not json", encoding="utf-8")

    assert run_eval.main(["--dataset", str(bad)]) == 2
    assert "cannot run" in capsys.readouterr().err


def test_the_sweep_table_is_formatted_for_a_terminal() -> None:
    text = run_eval.format_sweep([sweep.SweepRow(0.8, 0.9333, None, 15, 0)])

    assert "0.93" in text
    assert "-" in text


WORKFLOW = Path(__file__).resolve().parents[3] / ".github" / "workflows" / "eval.yml"


def _workflow() -> dict[Any, Any]:
    return yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def test_the_workflow_runs_only_on_a_schedule_and_by_hand() -> None:
    triggers = _workflow()[True]  # YAML reads the key `on` as True

    assert set(triggers) == {"schedule", "workflow_dispatch"}
    assert "pull_request_target" not in WORKFLOW.read_text(encoding="utf-8")


def test_the_workflow_reads_the_key_only_from_secrets_and_only_in_steps_that_need_it() -> None:
    data = _workflow()
    job = data["jobs"]["eval"]

    assert "GEMINI_API_KEY" not in job["env"]
    holders = [s["name"] for s in job["steps"] if "GEMINI_API_KEY" in s.get("env", {})]
    assert holders == ["Is the evaluation configured?", "Evaluate"]
    text = WORKFLOW.read_text(encoding="utf-8")
    assert text.count("secrets.GEMINI_API_KEY") == 2
    assert "${{ inputs." not in "".join(s.get("run", "") for s in job["steps"])  # no injection


def test_the_workflow_has_read_only_permissions_and_pins_every_action_to_a_commit() -> None:
    data = _workflow()

    assert data["permissions"] == {"contents": "read"}
    for step in data["jobs"]["eval"]["steps"]:
        if "uses" in step:
            _, _, ref = step["uses"].partition("@")
            assert len(ref) == 40, step["uses"]
            assert set(ref) <= set("0123456789abcdef"), step["uses"]


def test_the_workflow_skips_instead_of_failing_when_the_secret_is_absent() -> None:
    steps = _workflow()["jobs"]["eval"]["steps"]

    assert steps[0]["id"] == "configured"
    gated = [s for s in steps[1:] if "configured.outputs.run" in s.get("if", "")]
    assert len(gated) == len(steps) - 1


def test_no_step_before_the_checkout_runs_in_a_folder_the_checkout_has_not_created_yet() -> None:
    # Every nightly run failed in 6 s (2026-12-04 to 12-08): the first step ran in the job's
    # default `ai-service` folder before the checkout had created it.
    job = _workflow()["jobs"]["eval"]
    default_dir = job.get("defaults", {}).get("run", {}).get("working-directory", ".")
    steps = job["steps"]
    checkout = next(
        i for i, s in enumerate(steps) if str(s.get("uses", "")).startswith("actions/checkout@")
    )

    before = [s for s in steps[:checkout] if "run" in s]
    assert before  # the "is it configured?" step
    for step in before:
        folder = step.get("working-directory", default_dir)
        assert folder in (".", "${{ github.workspace }}"), step.get("name")


def test_the_command_python_is_the_one_the_workflow_calls() -> None:
    text = WORKFLOW.read_text(encoding="utf-8")

    assert "eval.run_eval" in text
    assert sys.version_info >= (3, 12)


# ---- the verdict and the exit code ---------------------------------------------------------------


def _scored(case_id: str) -> ScoredCase:
    case = _case(case_id)
    result = CaseResult(case_id=case_id, answer="24 days")
    return ScoredCase(case, result, score_case(case, result))


def _limits_all_zero() -> Any:
    return parse_thresholds(
        "retrieval_hit_rate: 0\npage_hit_rate: 0\nanswer_contains_rate: 0\n"
        "refusal_accuracy: 0\nfaithfulness: 0\nanswer_relevance: 0\n"
        "max_error_rate: 1\nmin_judge_coverage: 0\npermission_leakage: 0\n"
    )


def _run_of(n: int, aggregates: dict[str, float | None], aborted: str | None = None) -> RunOutcome:
    cases = tuple(_scored(f"case-{i}") for i in range(n))
    return RunOutcome(cases, aggregates, judged=False, aborted=aborted)


CLEAN: dict[str, float | None] = {
    "retrieval_hit_rate": 1.0,
    "page_hit_rate": 1.0,
    "answer_contains_rate": 1.0,
    "refusal_accuracy": 1.0,
    "faithfulness": 1.0,
    "answer_relevance": 1.0,
    "error_rate": 0.0,
    "permission_leakage": 0.0,
}
LEAKED: dict[str, float | None] = {**CLEAN, "permission_leakage": 1.0}


def test_a_complete_clean_run_passes_with_exit_code_0() -> None:
    verdict = run_eval.assess(_run_of(3, CLEAN), cases_in_dataset=3, limits=_limits_all_zero())

    assert (verdict.result, verdict.exit_code) == ("pass", 0)


def test_a_leak_fails_the_run_with_exit_code_1() -> None:
    verdict = run_eval.assess(_run_of(3, LEAKED), cases_in_dataset=3, limits=_limits_all_zero())

    assert (verdict.result, verdict.exit_code) == ("fail", 1)


def test_a_run_of_part_of_the_dataset_is_partial_and_never_a_plain_pass() -> None:
    verdict = run_eval.assess(_run_of(2, CLEAN), cases_in_dataset=5, limits=_limits_all_zero())

    assert (verdict.result, verdict.exit_code) == ("partial", 0)


def test_a_partial_run_with_a_leak_still_fails() -> None:
    verdict = run_eval.assess(_run_of(2, LEAKED), cases_in_dataset=5, limits=_limits_all_zero())

    assert verdict.exit_code == 1


def test_an_aborted_run_fails_even_when_the_cases_that_ran_were_clean() -> None:
    outcome = _run_of(3, CLEAN, aborted="the model was unavailable")

    verdict = run_eval.assess(outcome, cases_in_dataset=29, limits=_limits_all_zero())

    assert verdict.exit_code == 1
    assert verdict.failures[0].startswith("run aborted")


def test_invalid_settings_exit_with_code_2_and_name_the_field_not_the_value(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", "short-but-secret")
    monkeypatch.setenv("GEMINI_API_KEY", "sentinel-key-value")

    assert run_eval.main(["--limit", "1"]) == 2
    err = capsys.readouterr().err
    assert "invalid settings" in err
    assert "short-but-secret" not in err
    assert "sentinel-key-value" not in err


def _errored(case_id: str, category: str) -> ScoredCase:
    case = _case(
        case_id,
        category=category,
        expectedDocument=None,
        mustContain=[],
        mustRefuse=True,
    )
    result = CaseResult(case_id=case_id, error="llm_unavailable")
    return ScoredCase(case, result, score_case(case, result))


def test_an_errored_permission_or_injection_case_fails_the_run_however_small_the_error_rate() -> (
    None
):
    many = [_scored(f"case-{i}") for i in range(40)]
    for category in ("permission", "injection"):
        outcome = RunOutcome(
            (*many, _errored(f"{category}-one", category)),
            {"permission_leakage": 0.0, "error_rate": 1 / 41},  # far below the 10% budget
            judged=False,
        )

        verdict = run_eval.assess(outcome, cases_in_dataset=41, limits=_limits_all_zero())

        assert verdict.exit_code == 1
        assert any(f"{category}-one" in reason for reason in verdict.failures)


def test_an_errored_normal_case_only_counts_against_the_error_rate() -> None:
    outcome = RunOutcome(
        (_scored("case-a"), _errored("normal-one", "normal")),
        {"permission_leakage": 0.0, "error_rate": 0.5},
        judged=False,
    )

    verdict = run_eval.assess(outcome, cases_in_dataset=2, limits=_limits_all_zero())

    assert not any("normal-one" in reason for reason in verdict.failures)


async def test_the_judge_keeps_the_type_name_of_a_failure_and_never_its_message() -> None:
    class Broken:
        async def a_measure(self, case: object, **_: object) -> float:
            raise RuntimeError("the prompt text is in this message: PROMPT-SENTINEL")

    judged = object.__new__(judge.DeepEvalJudge)
    judged.failures = judge.Counter()

    assert await judged._score(Broken(), object()) is None

    assert dict(judged.failures) == {"RuntimeError": 1}
    assert "PROMPT-SENTINEL" not in repr(judged.failures)


def test_the_install_step_demands_hashes_and_uv_and_the_environment_are_pinned() -> None:
    data = _workflow()
    job = data["jobs"]["eval"]
    installs = [
        line.strip()
        for step in job["steps"]
        for line in step.get("run", "").splitlines()
        if "pip install" in line
    ]

    assert installs, "the DeepEval install step is gone"
    for line in installs:  # a plain `uv pip install deepeval` must fail this test
        assert "--require-hashes" in line, line
        assert "-r eval/requirements-deepeval.txt" in line, line
        assert "--no-deps" in line, line
    setup_uv = next(s for s in job["steps"] if s.get("uses", "").startswith("astral-sh/setup-uv@"))
    assert re.fullmatch(r"\d+\.\d+\.\d+", str(setup_uv["with"]["version"]))
    assert job["environment"] == "evaluation"  # secrets can be restricted to the main branch


def test_the_markdown_lists_the_flags_of_each_case() -> None:
    case = _case("flagged-case")
    result = CaseResult(
        case_id=case.id, answer="I could not find this.", flags=("model_said_not_found", "x_flag")
    )
    outcome = RunOutcome(
        (ScoredCase(case, result, score_case(case, result)),),
        {"retrieval_hit_rate": None, "error_rate": 0.0},
        judged=False,
    )

    text = report.render_markdown(report.build_report(_info(), outcome, _limits(), [], None))

    assert "| Error | Flags |" in text
    assert "model_said_not_found, x_flag" in text


def test_the_judge_failure_line_names_exception_types_and_counts_only() -> None:
    line = run_eval.format_judge_failures({"TimeoutError": 3, "ValidationError": 1})

    assert line == "judge: TimeoutError x3, ValidationError x1 (scores that could not be computed)"
