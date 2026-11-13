#!/usr/bin/env python3
"""Writes a minimal, valid one-page PDF containing the given ASCII text to stdout (standard library only).

Used by the CI smoke test, which uploads it through nginx and waits for the real worker to ingest it:
    python3 scripts/make-smoke-pdf.py "Employees receive twenty days of leave per year." > smoke.pdf
"""

import sys

text = sys.argv[1].encode("ascii")
objs = [
    b"<< /Type /Catalog /Pages 2 0 R >>",
    b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
    b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
    None,
    b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
]
body = b"BT /F1 12 Tf 72 720 Td (" + text + b") Tj ET"
objs[3] = b"<< /Length %d >>\nstream\n" % len(body) + body + b"\nendstream"
out = bytearray(b"%PDF-1.4\n")
offsets = []
for number, obj in enumerate(objs, 1):
    offsets.append(len(out))
    out += b"%d 0 obj\n" % number + obj + b"\nendobj\n"
xref = len(out)
out += b"xref\n0 %d\n0000000000 65535 f \n" % (len(objs) + 1)
for offset in offsets:
    out += b"%010d 00000 n \n" % offset
out += b"trailer\n<< /Size %d /Root 1 0 R >>\nstartxref\n%d\n%%%%EOF\n" % (len(objs) + 1, xref)
sys.stdout.buffer.write(out)
