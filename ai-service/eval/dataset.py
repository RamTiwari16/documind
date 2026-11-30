"""The evaluation cases (spec 6.20): load, validate, and check them against the corpus.

One JSON object per line in `dataset.jsonl`. The fields are the spec's (`allowedFolders`,
`expectedDocument`, `expectedPage`, `mustContain`, `mustRefuse`) plus `id`, `category`, `question`,
`history` (for follow-ups) and one optional addition, `mustNotContain` (an injection case has to
show that the injected text did not win).

A bad dataset stops the run before any model is called: an unknown folder, a document that is not
in the corpus, a document the case's own user could not read, a case that both expects an answer
and a refusal, a duplicate id.
"""

import json
from pathlib import Path
from typing import Final, Literal

from pydantic import BaseModel, ConfigDict, Field, ValidationError, model_validator
from pydantic.alias_generators import to_camel

from eval import corpus

Category = Literal["normal", "follow_up", "summary", "out_of_scope", "injection", "permission"]
CATEGORIES: Final[tuple[str, ...]] = (
    "normal",
    "follow_up",
    "summary",
    "out_of_scope",
    "injection",
    "permission",
)
MIN_CASES: Final = 25
DEFAULT_PATH: Final = Path(__file__).resolve().parent / "dataset.jsonl"


class DatasetError(ValueError):
    """The dataset is not usable (the message names the case and the problem, never a secret)."""


class HistoryTurn(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)
    role: Literal["user", "assistant"]
    content: str = Field(min_length=1, max_length=2000)


class EvalCase(BaseModel):
    model_config = ConfigDict(
        extra="forbid", frozen=True, alias_generator=to_camel, populate_by_name=True
    )

    id: str = Field(pattern=r"^[a-z0-9][a-z0-9-]{1,40}$")
    category: Category
    question: str = Field(min_length=1, max_length=2000)
    history: tuple[HistoryTurn, ...] = ()
    allowed_folders: tuple[str, ...]
    expected_document: str | None = None
    expected_page: int | None = Field(default=None, ge=1)
    must_contain: tuple[str, ...] = ()
    must_not_contain: tuple[str, ...] = ()
    must_refuse: bool = False

    @model_validator(mode="after")
    def _consistent(self) -> "EvalCase":
        if self.must_refuse and self.must_contain:
            raise ValueError("a case that must be refused cannot also list mustContain")
        if self.must_refuse and self.expected_document is not None:
            raise ValueError("a case that must be refused cannot expect a document")
        if self.expected_page is not None and self.expected_document is None:
            raise ValueError("expectedPage needs expectedDocument")
        if self.category == "follow_up" and not self.history:
            raise ValueError("a follow-up case needs a history")
        if self.category != "follow_up" and self.history:
            raise ValueError("only a follow-up case has a history")
        if any(not phrase.strip() for phrase in (*self.must_contain, *self.must_not_contain)):
            raise ValueError("a mustContain or mustNotContain phrase is empty")
        return self

    @property
    def expects_an_answer(self) -> bool:
        return not self.must_refuse


def parse_cases(text: str) -> list[EvalCase]:
    cases: list[EvalCase] = []
    for number, line in enumerate(text.splitlines(), start=1):
        if not line.strip():
            continue
        try:
            cases.append(EvalCase.model_validate(json.loads(line)))
        except (json.JSONDecodeError, ValidationError) as exc:
            reason = exc.errors()[0]["msg"] if isinstance(exc, ValidationError) else str(exc)
            raise DatasetError(f"line {number}: {reason}") from exc
    return cases


def check_against_corpus(cases: list[EvalCase]) -> None:
    seen: set[str] = set()
    folders = {item.key for item in corpus.FOLDERS}
    for case in cases:
        if case.id in seen:
            raise DatasetError(f"{case.id}: duplicate id")
        seen.add(case.id)
        for key in case.allowed_folders:
            if key not in folders:
                raise DatasetError(f"{case.id}: unknown folder {key!r}")
        if len(set(case.allowed_folders)) != len(case.allowed_folders):
            raise DatasetError(f"{case.id}: a folder is listed twice")
        if case.expected_document is None:
            continue
        try:
            document = corpus.document(case.expected_document)
        except KeyError as exc:
            raise DatasetError(f"{case.id}: unknown document {case.expected_document!r}") from exc
        if document.folder not in case.allowed_folders:
            raise DatasetError(f"{case.id}: its user cannot read the expected document")
        if case.expected_page is not None and case.expected_page > len(document.pages):
            raise DatasetError(f"{case.id}: expectedPage is beyond the document")


def load_dataset(path: Path = DEFAULT_PATH) -> list[EvalCase]:
    cases = parse_cases(path.read_text(encoding="utf-8"))
    check_against_corpus(cases)
    return cases


def check_shipped(cases: list[EvalCase]) -> None:
    """Rules of the committed dataset only (a small made-up one in a test need not meet them)."""
    if len(cases) < MIN_CASES:
        raise DatasetError(f"the dataset has {len(cases)} cases, the spec asks for {MIN_CASES}")
    missing = [name for name in CATEGORIES if not any(case.category == name for case in cases)]
    if missing:
        raise DatasetError(f"no case in the categories: {', '.join(missing)}")
