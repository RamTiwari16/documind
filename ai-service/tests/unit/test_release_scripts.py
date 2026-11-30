"""The release checks of M7 (`scripts/check-dependencies.py`, `scripts/check-docs.py`)."""

import importlib.util
import os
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


def test_the_deepeval_requirements_file_pins_every_package_with_a_hash() -> None:
    problems, packages = deps.deepeval_requirements()

    assert problems == []
    assert len(packages) > 50
    assert "deepeval" in {name.lower() for name, _ in packages}


def test_a_requirements_file_with_a_package_without_a_hash_or_a_banned_name_is_caught(
    tmp_path: Path,
) -> None:
    file = tmp_path / "requirements.txt"
    hash_a, hash_b = "a" * 64, "b" * 64
    lines = [
        "good==1.0 \\",
        f"    --hash=sha256:{hash_a}",
        "bare==2.0",
        "-e git+https://example.invalid/x.git#egg=x",
        "pymupdf==1.0 \\",
        f"    --hash=sha256:{hash_b}",
    ]
    file.write_text(os.linesep.join(lines) + os.linesep, encoding="utf-8")

    problems, packages = deps.deepeval_requirements(file)

    assert "deepeval requirements: bare has no hash" in problems
    assert any("not a pinned name==version" in problem for problem in problems)
    assert deps.banned("pymupdf", "1.0") is not None
    assert [name for name, _ in packages] == ["good", "bare", "pymupdf"]


def test_main_fails_when_the_deepeval_file_has_a_banned_package(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    file = tmp_path / "requirements.txt"
    file.write_text(
        os.linesep.join(["langchain==0.3.0 \\", "    --hash=sha256:" + "c" * 64]) + os.linesep,
        encoding="utf-8",
    )
    monkeypatch.setattr(deps, "DEEPEVAL_FILE", file)

    assert deps.main() == 1

    assert "deepeval requirements: langchain is banned" in capsys.readouterr().out
