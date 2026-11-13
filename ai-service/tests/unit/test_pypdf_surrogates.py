"""pypdf decodes broken font maps with `surrogatepass`: a page can hold a lone U+D800."""

import pytest

from app.adapters.extraction.pypdf_extractor import PypdfExtractor


def test_a_lone_surrogate_in_the_extracted_text_is_replaced_before_it_breaks_anything_downstream(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    class FakePage:
        def extract_text(self) -> str:
            return "\ud800B hello छु"

    class FakeReader:
        is_encrypted = False
        pages = (FakePage(),)

        def __init__(self, *args: object, **kwargs: object) -> None:
            pass

    monkeypatch.setattr("app.adapters.extraction.pypdf_extractor.PdfReader", FakeReader)

    [page] = PypdfExtractor(max_pages=5, max_chars=1000).extract(b"%PDF-")

    assert page.text == "�B hello छु"
    page.text.encode("utf-8")  # must not raise
