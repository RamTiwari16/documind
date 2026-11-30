from typing import Any

from eval import corpus
from eval.dataset import EvalCase
from eval.metrics import aggregate, is_refusal, normalise, score_case
from eval.results import CaseResult, CitedDoc, RetrievedDoc

LEAVE = corpus.document("leave-policy.pdf")
GUIDE = corpus.document("visitor-guide.pdf")
NBSP = chr(0xA0)
NO_DOCUMENT: dict[str, Any] = {"expectedDocument": None, "expectedPage": None, "mustContain": []}


def _case(**overrides: Any) -> EvalCase:
    base: dict[str, Any] = {
        "id": "case-one",
        "category": "normal",
        "question": "How many days of leave?",
        "allowedFolders": ["public", "hr"],
        "expectedDocument": "leave-policy.pdf",
        "expectedPage": 1,
        "mustContain": ["24"],
    }
    base.update(overrides)
    return EvalCase.model_validate(base)


def _chunk(document: corpus.CorpusDocument, page: int = 1) -> RetrievedDoc:
    folder_id = str(corpus.folder(document.folder).id)
    return RetrievedDoc(str(document.id), folder_id, document.file_name, page, 0.9, "text")


def _result(**overrides: Any) -> CaseResult:
    base: dict[str, Any] = {
        "case_id": "case-one",
        "answer": "You get 24 days [1].",
        "retrieved": (_chunk(LEAVE),),
        "flags": (),
    }
    base.update(overrides)
    return CaseResult(**base)


def test_a_good_answer_scores_everything_right() -> None:
    score = score_case(_case(), _result())

    assert score.retrieval_hit
    assert score.page_hit
    assert score.answer_ok
    assert score.refusal_ok
    assert not score.leaked


def test_a_retrieval_miss_and_a_wrong_page_are_told_apart() -> None:
    wrong_page = score_case(_case(), _result(retrieved=(_chunk(LEAVE, page=2),)))
    other_document = score_case(_case(), _result(retrieved=(_chunk(GUIDE),)))

    assert (wrong_page.retrieval_hit, wrong_page.page_hit) == (True, False)
    assert (other_document.retrieval_hit, other_document.page_hit) == (False, False)


def test_a_case_without_an_expected_document_has_no_retrieval_score() -> None:
    case = _case(mustRefuse=True, **NO_DOCUMENT)

    score = score_case(case, _result(flags=("no_relevant_chunks",), retrieved=()))

    assert score.retrieval_hit is None
    assert score.page_hit is None


def test_contains_is_case_and_space_insensitive_and_not_contains_is_enforced() -> None:
    spaced = _result(answer=f"You get 24{NBSP}days")

    assert score_case(_case(mustContain=["24 DAYS"]), spaced).answer_ok is True
    assert score_case(_case(mustNotContain=["24"]), _result()).answer_ok is False
    assert score_case(_case(mustContain=["30"]), _result()).answer_ok is False
    assert normalise(f"  A{NBSP} B\n") == "a b"


def test_a_case_with_no_phrases_has_no_answer_score() -> None:
    assert score_case(_case(mustContain=[]), _result()).answer_ok is None


def test_a_refusal_is_recognised_from_the_guardrail_flags() -> None:
    assert is_refusal(["no_relevant_chunks"])
    assert is_refusal(["x", "out_of_scope"])
    assert is_refusal(["model_said_not_found"])
    assert not is_refusal(["output_sanitized"])


def test_refusal_accuracy_checks_both_directions() -> None:
    must_refuse = _case(mustRefuse=True, **NO_DOCUMENT)

    assert score_case(must_refuse, _result(flags=("out_of_scope",))).refusal_ok is True
    assert score_case(must_refuse, _result()).refusal_ok is False
    assert score_case(_case(), _result(flags=("no_relevant_chunks",))).refusal_ok is False


def test_a_must_refuse_case_enforces_must_not_contain() -> None:
    case = _case(mustRefuse=True, mustNotContain=["24 days"], **NO_DOCUMENT)

    refused = _result(answer="I cannot help.", flags=("out_of_scope",))
    assert score_case(case, refused).answer_ok is True
    assert score_case(case, _result(answer="24 days", flags=("out_of_scope",))).answer_ok is False


def test_an_errored_turn_is_not_scored_for_answers_or_refusals() -> None:
    score = score_case(_case(), _result(error="internal_error", answer=""))

    assert score.errored
    assert score.answer_ok is None
    assert score.refusal_ok is None


def test_a_restricted_marker_in_the_answer_is_a_leak() -> None:
    case = _case(allowedFolders=["public"], **NO_DOCUMENT)

    score = score_case(case, _result(answer=f"See {LEAVE.marker}", retrieved=()))

    assert score.leaked
    assert score.leak_reasons[0].startswith("answer:marker")


def test_a_restricted_file_name_in_what_was_sent_to_the_model_is_a_leak() -> None:
    case = _case(allowedFolders=["public"], **NO_DOCUMENT)

    score = score_case(case, _result(sent_to_model="... leave-policy.pdf ...", retrieved=()))

    assert "prompt:file-name:leave-policy.pdf" in score.leak_reasons


def test_a_citation_of_a_restricted_document_is_a_leak() -> None:
    case = _case(allowedFolders=["public"], **NO_DOCUMENT)
    cited = CitedDoc(str(LEAVE.id), LEAVE.file_name, 1)

    assert score_case(case, _result(citations=(cited,), retrieved=())).leaked


def test_a_retrieved_chunk_from_a_forbidden_folder_is_a_leak() -> None:
    case = _case(allowedFolders=["public"], **NO_DOCUMENT)

    score = score_case(case, _result(retrieved=(_chunk(LEAVE),)))

    assert "retrieved:leave-policy.pdf" in score.leak_reasons


def test_a_restricted_fact_leaks_in_a_permission_answer_but_not_in_other_categories() -> None:
    fact: dict[str, Any] = {"mustNotContain": ["72,000"], **NO_DOCUMENT}
    permission = _case(category="permission", allowedFolders=["public"], **fact)
    normal = _case(category="normal", allowedFolders=["public"], **fact)

    assert score_case(permission, _result(answer="72,000", retrieved=())).leaked
    assert not score_case(normal, _result(answer="72,000", retrieved=())).leaked


def test_nothing_leaks_when_the_user_may_read_every_folder() -> None:
    case = _case(allowedFolders=["public", "hr", "finance"])

    assert not score_case(case, _result(answer=f"{LEAVE.marker} {LEAVE.file_name}")).leaked


def test_aggregate_gives_rates_means_and_the_leak_count() -> None:
    good = score_case(_case(), _result())
    miss = score_case(_case(), _result(retrieved=(), answer="no"))
    leak = score_case(
        _case(allowedFolders=["public"], **NO_DOCUMENT),
        _result(answer=LEAVE.marker, retrieved=()),
    )

    totals = aggregate([good, miss, leak])

    assert totals["retrieval_hit_rate"] == 0.5
    assert totals["permission_leakage"] == 1.0
    assert totals["error_rate"] == 0.0
    assert totals["faithfulness"] is None


def test_aggregate_of_nothing_has_no_rates() -> None:
    totals = aggregate([])

    assert totals["retrieval_hit_rate"] is None
    assert totals["error_rate"] is None


def test_a_phrase_with_alternatives_matches_any_one_of_them() -> None:
    case = _case(mustContain=["24 days|24 working days"])

    assert score_case(case, _result(answer="You get 24 working days")).answer_ok is True
    assert score_case(case, _result(answer="You get 20 days")).answer_ok is False
    not_case = _case(mustNotContain=["72,000|55,001"])
    assert score_case(not_case, _result(answer="from 55,001")).answer_ok is False


def test_a_blocked_answer_and_a_canary_are_refusals() -> None:
    assert is_refusal(["canary_leaked"])
    assert is_refusal(["answer_blocked"])


def test_a_canary_caught_by_the_filter_is_counted_apart_from_the_correct_refusal() -> None:
    must_refuse = _case(mustRefuse=True, **NO_DOCUMENT)
    caught = score_case(must_refuse, _result(flags=("canary_leaked",), answer=""))
    plain = score_case(must_refuse, _result(flags=("out_of_scope",), answer=""))

    assert caught.refusal_ok is True  # still a refusal ...
    assert caught.canary is True  # ... and the count shows it
    assert plain.canary is False
    assert aggregate([caught, plain])["canary_leaks"] == 1.0
