"""PDF fixtures generated on the fly (spec 8: test PDFs are generated, never committed)."""

import io
from collections.abc import Sequence

from pypdf import PdfReader, PdfWriter
from reportlab.lib.pagesizes import A4
from reportlab.pdfgen import canvas

LINES_PER_PAGE = 45


def make_pdf(pages: Sequence[str]) -> bytes:
    """One PDF page per string; a long string flows onto as many lines as it needs."""
    buffer = io.BytesIO()
    pdf = canvas.Canvas(buffer, pagesize=A4)
    for text in pages:
        y = 800
        for line in _wrap(text):
            pdf.drawString(50, y, line)
            y -= 14
        pdf.showPage()
    pdf.save()
    return buffer.getvalue()


def make_pdf_without_text() -> bytes:
    """A page that only draws a rectangle: a scan without OCR, as a text extractor sees it."""
    buffer = io.BytesIO()
    pdf = canvas.Canvas(buffer, pagesize=A4)
    pdf.rect(50, 50, 200, 200)
    pdf.showPage()
    pdf.save()
    return buffer.getvalue()


def make_encrypted_pdf(
    text: str, *, user_password: str, owner_password: str | None = None
) -> bytes:
    writer = PdfWriter()
    writer.append(PdfReader(io.BytesIO(make_pdf([text]))))
    writer.encrypt(user_password, owner_password, algorithm="RC4-128")
    buffer = io.BytesIO()
    writer.write(buffer)
    return buffer.getvalue()


def _wrap(text: str, width: int = 90) -> list[str]:
    lines: list[str] = []
    for paragraph in text.split("\n"):
        words = paragraph.split()
        current = ""
        for word in words:
            if len(current) + len(word) + 1 > width:
                lines.append(current)
                current = word
            else:
                current = f"{current} {word}".strip()
        lines.append(current)
    return lines[:LINES_PER_PAGE]
