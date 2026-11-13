"""PDF text with pypdf (BSD-3). Runs inside the worker only: it parses untrusted files.

Limits (pages, characters) are applied before and while extracting, so a small file that expands
into a huge text cannot exhaust memory. A page whose text cannot be read is returned empty rather
than failing the whole document. Failures raise `PermanentIngestionError`: the same bytes will
fail the same way, so retrying is pointless.

pypdf logs fragments of the file it chokes on (for example "invalid pdf header: b'...'"), which
would copy document content into our logs, so its logger is silenced.
"""

import logging
from io import BytesIO

from pypdf import PasswordType, PdfReader

from app.core.chunking import PageText
from app.core.errors import IngestionError, PermanentIngestionError
from app.core.text import scrub_surrogates

logging.getLogger("pypdf").setLevel(logging.CRITICAL)


class PypdfExtractor:
    def __init__(self, *, max_pages: int, max_chars: int) -> None:
        self._max_pages = max_pages
        self._max_chars = max_chars

    def extract(self, data: bytes) -> list[PageText]:
        try:
            return self._extract(data)
        except IngestionError:
            raise
        except Exception as exc:  # pypdf raises many types for malformed input
            raise PermanentIngestionError("Pdf.Unreadable") from exc

    def _extract(self, data: bytes) -> list[PageText]:
        reader = PdfReader(BytesIO(data), strict=False)
        if reader.is_encrypted and reader.decrypt("") == PasswordType.NOT_DECRYPTED:
            raise PermanentIngestionError("Pdf.Encrypted")

        if len(reader.pages) > self._max_pages:
            raise PermanentIngestionError("Pdf.TooManyPages")

        pages: list[PageText] = []
        total = 0
        for number, page in enumerate(reader.pages, start=1):
            try:
                text = scrub_surrogates(page.extract_text() or "")
            except Exception:  # one corrupt page must not spoil the others
                text = ""
            total += len(text)
            if total > self._max_chars:
                raise PermanentIngestionError("Pdf.TooMuchText")
            pages.append(PageText(number, text))
        return pages
