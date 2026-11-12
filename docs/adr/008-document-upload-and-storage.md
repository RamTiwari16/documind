# ADR-008: Document upload, storage and what each role sees

- Status: Accepted
- Date: 2026-11-12
- Milestone: M2

## Context

Spec 7 asks for PDF-only uploads checked by file signature, a configurable size cap (20 MB), random storage names, no user-supplied
paths, rate limiting on uploads and no personal data in logs or audit. Spec 10 asks for the injection flag to be visible to the Admin.
The upload is also the first endpoint that takes a large, untrusted body, and its files are read by another container.

## Decision

1. **One multipart file.** `POST /api/folders/{id}/documents` takes `multipart/form-data` with exactly one file (any other shape is
   400 `Document.OneFileRequired`). A JWT in the `Authorization` header authenticates it, never a cookie, so antiforgery is switched
   off for this route only.
2. **Checks in a fixed order, cheapest first, before the file is kept.** Folder access (404 for a folder you cannot read, 403 for
   read-only, ADR-003) -> the name -> the first five bytes are `%PDF-` -> the size while streaming. A name that is not `.pdf` is
   refused before a byte is read; a PDF with the wrong extension and a non-PDF with the right one are both refused (extension and
   signature are both required). The request body has its own limit (cap + 1 MiB of multipart framing) that replaces the 64 KB default
   of `RequestBodyLimitMiddleware`; the cap itself is counted while the bytes are written, so it does not trust `Content-Length`.
3. **The file name is a label.** Only the last path part is kept; control characters and Unicode format characters (the right-to-left
   override that can make `report<RLO>gpj.pdf` *display* as `reportfdp.jpg`, zero-width characters) are removed; at most 255
   characters. It is never used as a path and never written to audit details or logs.
4. **Storage.** `{folderId:N}/{random guid}.pdf` under `Storage:RootPath` (a shared Docker volume, `/data/files`, mounted **read-only**
   in the worker). The bytes go to a temporary file in `.incoming/` while the size is counted and the SHA-256 computed, then move to
   the final name in one step, so no half-written file ever has a final name. On Linux the file is 0644 and the folder 0755 whatever
   the container's umask is, because the worker runs as another user and must read them.
5. **Commit order.** The file is written first, then the `Documents` row, the outbox message and the audit entry commit together; if
   that commit fails the file is removed. A delete commits the row removal, the `document.deleted` message and the audit entry
   together and removes the file **afterwards** (if that fails the row is already gone and only an unreachable file remains, which
   the storage logs; the cost of the other order would be a row pointing at nothing).
6. **Audit** records ids, folder and size (`folder=...;size=...`), never the file name: names routinely carry personal data
   ("Aadhaar 1234 5678 9012 - Ram Kumar.pdf").
7. **Who sees what.** Everyone who can read the folder sees id, name, size, status, chunk count and dates. **Write access** also shows
   the error code of a failed document (they can act on it). **Only the Admin** sees `injectionFlagged`. The two fields are absent
   from the JSON, not null, for everyone else. A document in a folder you cannot read is `Document.NotFound`, exactly like a document
   that does not exist.
8. **Upload rate limit** (`RateLimiting:UploadPerMinute`, default 20) is per signed-in user and implemented as an endpoint filter, not
   in the global rate-limiter middleware, which runs before authentication and could only key on the address. It is per API process,
   like the login gate (ADR-002).
9. **Parsing untrusted PDFs** happens only in the worker (a non-root container, read-only files, all capabilities dropped, no inbound
   port). pypdf is given a page cap (500) and a text cap (5,000,000 characters) and its own logger is silenced, because it echoes
   fragments of the input it chokes on. One unreadable page yields an empty page rather than failing the document.

## Consequences

- The size and signature rules are enforced in the Application layer (handler), so no other caller of the use case can skip them.
- **Known gap:** PDF parsing is bounded by size, pages and characters but **not by wall-clock time**; a crafted PDF could keep one
  worker thread busy. Process isolation with a timeout (extract in a child process and kill it) is the fix and is listed in
  `PROGRESS.md` and for the M7 threat model.
- A scanned PDF without a text layer fails with `Pdf.NoText`; OCR is out of scope.
- Duplicate uploads are not detected: the same file uploaded twice is two documents and, in M3, duplicate chunks. A content-hash
  check per folder is a cheap follow-up.
- On Windows the file-mode step is skipped (the Docker image is Linux); the Linux CI job runs the test that asserts the modes.
