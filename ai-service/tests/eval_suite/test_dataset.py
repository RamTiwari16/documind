import json
from collections import Counter

import pytest

from eval import corpus, dataset
from eval.dataset import DatasetError, check_against_corpus, parse_cases


def _case(**overrides: object) -> dict[str, object]:
    base: dict[str, object] = {
        "id": "case-one",
        "category": "normal",
        "question": "What are the reception opening hours?",
        "allowedFolders": ["public"],
        "expectedDocument": "visitor-guide.pdf",
        "expectedPage": 1,
        "mustContain": ["9:00"],
    }
    base.update(overrides)
    return base


def _load(*cases: dict[str, object]) -> list[dataset.EvalCase]:
    parsed = parse_cases("\n".join(json.dumps(case) for case in cases))
    check_against_corpus(parsed)
    return parsed


def test_the_shipped_dataset_has_at_least_25_valid_cases_in_all_six_categories() -> None:
    cases = dataset.load_dataset()

    dataset.check_shipped(cases)
    assert len(cases) >= 25
    assert set(Counter(case.category for case in cases)) == set(dataset.CATEGORIES)


def test_every_shipped_case_names_only_corpus_folders_and_documents() -> None:
    for case in dataset.load_dataset():
        assert set(case.allowed_folders) <= {item.key for item in corpus.FOLDERS}
        if case.expected_document:
            assert corpus.document(case.expected_document).folder in case.allowed_folders


def test_the_shipped_dataset_has_permission_cases_whose_answer_is_in_a_forbidden_folder() -> None:
    forbidden = [
        case
        for case in dataset.load_dataset()
        if case.category == "permission" and case.must_refuse
    ]

    assert len(forbidden) >= 4


def test_a_valid_case_loads() -> None:
    [case] = _load(_case())

    assert case.expected_page == 1
    assert case.must_contain == ("9:00",)


@pytest.mark.parametrize(
    "bad",
    [
        _case(category="nonsense"),
        _case(unexpected="field"),
        _case(question=""),
        _case(id="Bad Id"),
        _case(mustRefuse=True),  # refuse and mustContain
        _case(mustRefuse=True, mustContain=[], expectedDocument="visitor-guide.pdf"),
        _case(expectedDocument=None, expectedPage=1),
        _case(mustContain=[" "]),
        _case(category="follow_up"),  # no history
        _case(history=[{"role": "user", "content": "hi"}]),  # history on a normal case
    ],
)
def test_a_malformed_case_is_rejected(bad: dict[str, object]) -> None:
    with pytest.raises(DatasetError):
        _load(bad)


def test_a_line_that_is_not_json_is_rejected_with_its_line_number() -> None:
    with pytest.raises(DatasetError, match="line 2"):
        parse_cases(json.dumps(_case()) + "\nnot json")


def test_an_unknown_folder_is_rejected() -> None:
    with pytest.raises(DatasetError, match="unknown folder"):
        _load(_case(allowedFolders=["secret"]))


def test_an_unknown_document_is_rejected() -> None:
    with pytest.raises(DatasetError, match="unknown document"):
        _load(_case(expectedDocument="nope.pdf"))


def test_a_document_the_user_cannot_read_is_rejected() -> None:
    with pytest.raises(DatasetError, match="cannot read"):
        _load(_case(expectedDocument="leave-policy.pdf"))


def test_a_page_beyond_the_document_is_rejected() -> None:
    with pytest.raises(DatasetError, match="beyond"):
        _load(_case(expectedPage=9))


def test_a_duplicate_id_is_rejected() -> None:
    with pytest.raises(DatasetError, match="duplicate"):
        _load(_case(), _case())


def test_a_dataset_with_too_few_cases_fails_the_shipped_checks() -> None:
    with pytest.raises(DatasetError, match="spec asks for"):
        dataset.check_shipped(_load(_case()))


def test_every_document_has_a_unique_marker_printed_on_its_last_page() -> None:
    markers = [item.marker for item in corpus.DOCUMENTS]

    assert len(set(markers)) == len(markers)
    for item in corpus.DOCUMENTS:
        assert item.marker in item.pages[-1]


def test_documents_outside_lists_exactly_the_forbidden_folders() -> None:
    outside = corpus.documents_outside(("public",))

    assert {item.folder for item in outside} == {"hr", "finance"}
    assert corpus.documents_outside(("public", "hr", "finance")) == []


def test_every_expected_page_is_the_start_page_of_a_chunk_of_that_document() -> None:
    from app.core.chunking import chunk_pages
    from eval.pipeline import CHUNK_TARGET_TOKENS

    for case in dataset.load_dataset():
        if case.expected_page is None or case.expected_document is None:
            continue
        pages = {
            chunk.page
            for chunk in chunk_pages(
                corpus.document(case.expected_document).page_texts(),
                target_tokens=CHUNK_TARGET_TOKENS,
                overlap_ratio=0.15,
            )
        }
        assert case.expected_page in pages, case.id


def test_every_must_contain_phrase_has_an_alternative_that_is_in_the_expected_document() -> None:
    for case in dataset.load_dataset():
        if case.expected_document is None:
            continue
        text = " ".join(corpus.document(case.expected_document).pages).casefold()
        for phrase in case.must_contain:
            options = [option.casefold() for option in phrase.split("|")]
            assert any(option in text for option in options), (
                f"{case.id}: no alternative of {phrase!r} is in {case.expected_document}"
            )
