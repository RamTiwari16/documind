"""The pypdf adapter: bytes -> text per page, or a classified permanent failure."""

import logging
import re
from pathlib import Path

import pytest

from app.adapters.extraction.pypdf_extractor import PypdfExtractor
from app.core.errors import MESSAGES, PermanentIngestionError
from tests.pdfs import make_encrypted_pdf, make_pdf, make_pdf_without_text

APP_ROOT = Path(__file__).resolve().parents[2] / "app"


def _extractor(max_pages: int = 50, max_chars: int = 100_000) -> PypdfExtractor:
    return PypdfExtractor(max_pages=max_pages, max_chars=max_chars)


def test_each_page_comes_back_with_its_number_and_text() -> None:
    pdf = make_pdf(["Leave policy page one", "Travel policy page two", "Expense policy page three"])

    pages = _extractor().extract(pdf)

    assert [page.number for page in pages] == [1, 2, 3]
    assert "Leave policy" in pages[0].text
    assert "Travel policy" in pages[1].text
    assert "Expense policy" in pages[2].text


def test_a_long_page_keeps_all_its_words() -> None:
    words = [f"word{i}" for i in range(300)]

    pages = _extractor().extract(make_pdf([" ".join(words)]))

    assert set(words) <= set(pages[0].text.split())


def test_a_page_without_text_is_returned_empty_so_the_service_can_decide() -> None:
    pages = _extractor().extract(make_pdf_without_text())

    assert [page.text.strip() for page in pages] == [""]


def test_a_pdf_with_only_an_owner_password_is_readable() -> None:
    pdf = make_encrypted_pdf("Open to readers", user_password="", owner_password="owner-secret")

    pages = _extractor().extract(pdf)

    assert "Open to readers" in pages[0].text


def test_a_pdf_that_needs_a_password_is_refused() -> None:
    pdf = make_encrypted_pdf("Private", user_password="user-secret", owner_password="owner-secret")

    with pytest.raises(PermanentIngestionError) as error:
        _extractor().extract(pdf)

    assert error.value.code == "Pdf.Encrypted"


@pytest.mark.parametrize(
    "data",
    [b"", b"not a pdf at all", b"%PDF-1.7\n1 0 obj\n<< /Broken", make_pdf(["fine"])[:200]],
)
def test_bytes_that_are_not_a_readable_pdf_are_refused(data: bytes) -> None:
    with pytest.raises(PermanentIngestionError) as error:
        _extractor().extract(data)

    assert error.value.code == "Pdf.Unreadable"


def test_a_pdf_with_too_many_pages_is_refused() -> None:
    pdf = make_pdf([f"page {i}" for i in range(6)])

    with pytest.raises(PermanentIngestionError) as error:
        _extractor(max_pages=5).extract(pdf)

    assert error.value.code == "Pdf.TooManyPages"


def test_a_pdf_exactly_at_the_page_limit_is_accepted() -> None:
    pages = _extractor(max_pages=5).extract(make_pdf([f"page {i}" for i in range(5)]))

    assert len(pages) == 5


def test_a_pdf_with_too_much_text_is_refused() -> None:
    pdf = make_pdf(["lorem ipsum " * 60] * 4)

    with pytest.raises(PermanentIngestionError) as error:
        _extractor(max_chars=500).extract(pdf)

    assert error.value.code == "Pdf.TooMuchText"


def test_one_page_that_cannot_be_read_does_not_spoil_the_others(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    from pypdf import PageObject

    original = PageObject.extract_text
    calls = {"count": 0}

    def flaky(self: PageObject, *args: object, **kwargs: object) -> str:
        calls["count"] += 1
        if calls["count"] == 2:
            raise ValueError("corrupt content stream")
        return original(self, *args, **kwargs)  # type: ignore[arg-type]

    monkeypatch.setattr(PageObject, "extract_text", flaky)

    pages = _extractor().extract(make_pdf(["first page", "second page", "third page"]))

    assert [page.number for page in pages] == [1, 2, 3]
    assert pages[1].text == ""
    assert "first page" in pages[0].text
    assert "third page" in pages[2].text


def test_pypdf_does_not_write_fragments_of_the_input_to_the_log(
    caplog: pytest.LogCaptureFixture,
) -> None:
    caplog.set_level(logging.DEBUG)

    with pytest.raises(PermanentIngestionError):
        _extractor().extract(b"xylophone-sentinel this is not a pdf")

    assert "xylophone" not in "\n".join(record.getMessage() for record in caplog.records)


def test_every_error_code_used_in_the_app_has_a_fixed_message() -> None:
    pattern = re.compile(r"(?:Permanent|Transient)IngestionError\(\s*\"([A-Za-z.]+)\"")
    used = {
        code
        for file in APP_ROOT.rglob("*.py")
        for code in pattern.findall(file.read_text(encoding="utf-8"))
    }

    assert used  # the pattern still finds the call sites
    assert used <= set(MESSAGES), f"no message for: {sorted(used - set(MESSAGES))}"
