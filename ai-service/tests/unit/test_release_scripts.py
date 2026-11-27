"""The release checks of M7 (`scripts/check-dependencies.py`, `scripts/check-docs.py`)."""

import importlib.util
from pathlib import Path
from types import ModuleType

import pytest

SCRIPTS = Path(__file__).resolve().parents[3] / "scripts"


def _load(name: str) -> ModuleType:
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), SCRIPTS / f"{name}.py")
    assert spec is not None
    assert spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


deps = _load("check-dependencies")
docs = _load("check-docs")


def test_the_dependency_document_matches_the_manifests_and_lock_files(
    capsys: pytest.CaptureFixture[str],
) -> None:
    assert deps.main() == 0, capsys.readouterr().out


def test_every_markdown_link_in_the_release_documents_resolves(
    capsys: pytest.CaptureFixture[str],
) -> None:
    assert docs.main() == 0, capsys.readouterr().out


def test_a_row_names_every_package_it_groups_and_ignores_a_note_in_brackets() -> None:
    scopes: set[str] = set()
    rows = deps.doc_rows(
        "| a / B_c | 1 / 2 | MIT |\n| uvloop (Linux only) | 0.23.0 | MIT |\n"
        "| @angular/* (core) | 22.2.x | MIT |\n|---|---|---|\n",
        scopes,
    )

    assert set(rows) == {"a", "b-c", "uvloop", "@angular/*"}
    assert scopes == {"@angular/"}


@pytest.mark.parametrize(
    ("name", "version", "banned"),
    [
        ("MediatR", "13.0.0", True),
        ("MediatR", "12.5.0", False),
        ("AutoMapper", "15.0.1", True),
        ("FluentAssertions", "8.0.0", True),
        ("FluentAssertions", "7.2.0", False),
        ("MassTransit", "9.1.0", True),
        ("PyMuPDF", "1.0", True),
        ("langchain-core", "0.3", True),
        ("llama-index", "0.1", True),
        ("httpx", "0.28", False),
    ],
)
def test_the_banned_libraries_are_recognised_by_name_and_version(
    name: str, version: str, banned: bool
) -> None:
    assert (deps.banned(name, version) is not None) is banned


def test_a_broken_relative_link_is_reported_and_a_good_one_is_not(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    (tmp_path / "there.md").write_text("x", encoding="utf-8")
    page = tmp_path / "page.md"
    page.write_text(
        "[ok](there.md#section) [bad](missing.md) [web](https://example.org) "
        "[anchor](#top) `[code](nope.md)`\n```\n[fenced](nope.md)\n```\n",
        encoding="utf-8",
    )
    monkeypatch.setattr(docs, "ROOT", tmp_path)

    problems = docs.broken_links(page)

    assert problems == ["page.md: broken link missing.md"]


def test_an_unclosed_code_fence_is_reported(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    page = tmp_path / "page.md"
    page.write_text("```mermaid\ngraph TD\n", encoding="utf-8")
    monkeypatch.setattr(docs, "ROOT", tmp_path)

    assert len(docs.unclosed_mermaid(page)) == 1
