"""The PDF parser runs in a child process that is killed on a time limit (security review F1 of M2).

Real subprocesses are used (no network, no broker, no database): the point is exactly that the
parent survives whatever the child does. The timeout tests use a child that only sleeps, so they
take well under a second."""

import io
import json
import sys
import time
import types
from typing import Any

import pytest

from app.adapters.extraction import child
from app.adapters.extraction.sandboxed import SandboxedExtractor
from app.core.errors import PermanentIngestionError, TransientIngestionError
from tests.pdfs import make_encrypted_pdf, make_pdf


def _python(code: str) -> list[str]:
    return [sys.executable, "-c", code]


def _extractor(command: list[str] | None = None, **changes: Any) -> SandboxedExtractor:
    values: dict[str, Any] = {
        "max_pages": 50,
        "max_chars": 100_000,
        "timeout_seconds": 60.0,
        "memory_limit_mb": 0,
        "command": command,
    }
    values.update(changes)
    return SandboxedExtractor(**values)


# --- the real child ---------------------------------------------------------------------------


def test_the_child_reads_a_pdf_and_returns_every_page() -> None:
    pages = _extractor().extract(make_pdf(["Leave policy page one", "Travel policy page two"]))

    assert [page.number for page in pages] == [1, 2]
    assert "Leave policy" in pages[0].text
    assert "Travel policy" in pages[1].text


def test_the_child_keeps_non_latin_text_intact() -> None:
    pages = _extractor().extract(make_pdf(["Cafe Zurich resume"]))

    assert "Cafe" in pages[0].text


def test_a_permanent_failure_in_the_child_keeps_its_code() -> None:
    pdf = make_encrypted_pdf("Private", user_password="user-secret", owner_password="owner-secret")

    with pytest.raises(PermanentIngestionError) as error:
        _extractor().extract(pdf)

    assert error.value.code == "Pdf.Encrypted"


def test_the_limits_are_passed_to_the_child() -> None:
    with pytest.raises(PermanentIngestionError) as error:
        _extractor(max_pages=1).extract(make_pdf(["one", "two"]))

    assert error.value.code == "Pdf.TooManyPages"


def test_bytes_that_are_not_a_pdf_are_unreadable_not_a_crash() -> None:
    with pytest.raises(PermanentIngestionError) as error:
        _extractor().extract(b"definitely not a pdf")

    assert error.value.code == "Pdf.Unreadable"


# --- what the parent does when the child misbehaves --------------------------------------------


def test_a_child_that_takes_too_long_is_killed_and_the_document_fails_as_too_complex() -> None:
    started = time.monotonic()

    with pytest.raises(PermanentIngestionError) as error:
        _extractor(_python("import time; time.sleep(60)"), timeout_seconds=0.5).extract(b"%PDF-")

    assert error.value.code == "Pdf.TooComplex"
    assert time.monotonic() - started < 20, "the parent waited for the child instead of killing it"


def test_a_child_that_crashes_makes_the_document_unreadable() -> None:
    with pytest.raises(PermanentIngestionError) as error:
        _extractor(_python("import os; os._exit(139)")).extract(b"%PDF-")

    assert error.value.code == "Pdf.Unreadable"


@pytest.mark.parametrize(
    "output",
    ["", "not json", "[]", '{"pages": 5}', '{"pages": [["x", "y", "z"]]}', '{"nothing": 1}'],
)
def test_output_that_is_not_the_agreed_shape_makes_the_document_unreadable(output: str) -> None:
    command = _python(f"import sys; sys.stdin.buffer.read(); sys.stdout.write({output!r})")

    with pytest.raises(PermanentIngestionError) as error:
        _extractor(command).extract(b"%PDF-")

    assert error.value.code == "Pdf.Unreadable"


def test_an_error_code_the_worker_does_not_know_is_not_passed_on() -> None:
    # A compromised child must not be able to put its own text into the code the API stores and
    # shows.
    payload = json.dumps({"error": "Pdf.Encrypted<script>"})
    command = _python(f"import sys; sys.stdin.buffer.read(); sys.stdout.write({payload!r})")

    with pytest.raises(PermanentIngestionError) as error:
        _extractor(command).extract(b"%PDF-")

    assert error.value.code == "Pdf.Unreadable"


def test_a_child_that_cannot_be_started_is_a_transient_failure() -> None:
    with pytest.raises(TransientIngestionError):
        _extractor(["this-program-does-not-exist-anywhere"]).extract(b"%PDF-")


def test_the_child_gets_no_secrets_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    for name in ("GEMINI_API_KEY", "INTERNAL_API_KEY", "RABBITMQ_PASSWORD", "QDRANT_API_KEY"):
        monkeypatch.setenv(name, "secret-value-for-" + name)
    code = (
        "import json, os, sys; sys.stdin.buffer.read();"
        "sys.stdout.write(json.dumps({'pages': [[1, ' '.join(sorted(os.environ))]]}))"
    )

    seen = _extractor(_python(code)).extract(b"%PDF-")[0].text

    assert seen
    assert not any(secret in seen for secret in ("GEMINI", "INTERNAL", "RABBITMQ", "QDRANT"))


def test_the_pdf_bytes_reach_the_child_on_stdin_unchanged() -> None:
    code = (
        "import json, sys; data = sys.stdin.buffer.read();"
        "sys.stdout.write(json.dumps({'pages': [[1, str(len(data))]]}))"
    )

    pages = _extractor(_python(code)).extract(b"x" * 123_456)

    assert pages[0].text == "123456"


# --- the child's own main(), in-process so that it is measured ---------------------------------


def _run_child(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str], data: bytes, *args: str
) -> tuple[int, str]:
    stdin = types.SimpleNamespace(buffer=io.BytesIO(data))
    monkeypatch.setattr(sys, "stdin", stdin)
    code = child.main(["child", *args])
    return code, capsys.readouterr().out


def test_child_main_prints_the_pages_as_json(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    code, out = _run_child(monkeypatch, capsys, make_pdf(["Hello world"]), "10", "10000", "0")

    assert code == 0
    assert json.loads(out)["pages"][0][0] == 1
    assert "Hello world" in json.loads(out)["pages"][0][1]


def test_child_main_prints_the_error_code_of_a_permanent_failure(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    code, out = _run_child(monkeypatch, capsys, make_pdf(["a", "b"]), "1", "10000", "0")

    assert code == 0
    assert json.loads(out) == {"error": "Pdf.TooManyPages"}


def test_child_main_reports_running_out_of_memory_as_too_complex(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    def explode(self: object, data: bytes) -> list[object]:
        raise MemoryError

    monkeypatch.setattr(child.PypdfExtractor, "extract", explode)

    code, out = _run_child(monkeypatch, capsys, b"%PDF-", "10", "10000", "0")

    assert code == 0
    assert json.loads(out) == {"error": "Pdf.TooComplex"}


def test_child_main_exits_non_zero_for_a_failure_it_cannot_classify(
    monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    def explode(self: object, data: bytes) -> list[object]:
        raise child.IngestionError("Unexpected", permanent=False)

    monkeypatch.setattr(child.PypdfExtractor, "extract", explode)

    code, _ = _run_child(monkeypatch, capsys, b"%PDF-", "10", "10000", "0")

    assert code == 3


def test_the_child_applies_the_memory_cap_where_the_platform_has_one(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    calls: list[tuple[int, tuple[int, int]]] = []
    fake = types.SimpleNamespace(
        RLIMIT_AS=9, setrlimit=lambda which, limits: calls.append((which, limits))
    )
    monkeypatch.setitem(sys.modules, "resource", fake)

    child._limit_memory(256)

    assert calls == [(9, (256 * 1024 * 1024, 256 * 1024 * 1024))]


def test_a_memory_limit_of_zero_means_no_cap(monkeypatch: pytest.MonkeyPatch) -> None:
    calls: list[object] = []
    fake = types.SimpleNamespace(RLIMIT_AS=9, setrlimit=lambda *args: calls.append(args))
    monkeypatch.setitem(sys.modules, "resource", fake)

    child._limit_memory(0)

    assert calls == []


def test_a_platform_without_the_resource_module_runs_uncapped(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setitem(sys.modules, "resource", None)  # an import of None raises ImportError

    child._limit_memory(256)  # must not raise


def test_a_child_that_exits_with_an_error_is_not_believed_even_if_it_printed_pages() -> None:
    code = (
        "import sys; sys.stdin.buffer.read();"
        'sys.stdout.write(\'{"pages": [[1, "half a document"]]}\'); sys.exit(3)'
    )

    with pytest.raises(PermanentIngestionError) as error:
        _extractor(_python(code)).extract(b"%PDF-")

    assert error.value.code == "Pdf.Unreadable"
