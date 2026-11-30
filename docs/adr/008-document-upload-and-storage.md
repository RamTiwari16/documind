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
8. **Upload rate limit** (`RateLimiting:UploadPerMinute`, default 20) is per signed-in user and implemented as a filter on the upload action (an endpoint filter when written, an MVC resource filter since ADR-009), not
   in the global rate-limiter middleware, which runs before authentication and could only key on the address. It is per API process,
   like the login gate (ADR-002).
9. **Parsing untrusted PDFs** happens only in the worker (a non-root container, read-only files, all capabilities dropped, no inbound
   port). pypdf is given a page cap (500) and a text cap (5,000,000 characters) and its own logger is silenced, because it echoes
   fragments of the input it chokes on. One unreadable page yields an empty page rather than failing the document.
   **It runs in a child process** (`SandboxedExtractor`): the page and character caps do not bound time (the character cap is checked
   after a page is done, and pypdf's extraction is superlinear: a 3 KB PDF with one page of 1.7 million characters took about 2.5
   minutes; a 140 KB file of 30 pages sharing one 70 MB stream took 5), a thread cannot be killed, and the worker handles one message at
   a time. The child gets the bytes on stdin, a nearly empty environment (no keys), a memory cap on Linux (`PDF_MEMORY_LIMIT_MB`, 2048)
   and is killed after `PDF_TIMEOUT_SECONDS` (60): the document fails permanently with `Pdf.TooComplex`. Whatever the child prints, only
   error codes the worker defines are passed on. The child writes ASCII-escaped JSON as bytes: a pipe's text encoding depends on the
   platform (cp1252 on Windows cannot carry Hindi) and no UTF-8 can carry a lone surrogate, which pypdf produces from a broken font
   map; lone surrogates are replaced by U+FFFD where the text is extracted and again where it is read back (found in review round 2).
   **This is a resource limit, not a security boundary.** The child runs as the same user as the worker: on Linux a parser that has been
   taken over could read `/proc/<parent>/environ` (the broker password, the Qdrant key), reach the network and read files. It also has
   no cap on what it prints (a child flooding stdout makes the parent buffer it), and a grandchild would survive the timeout kill (only
   the direct child is killed; a process group would fix that). All of these need code execution inside pypdf. The real fixes are
   per-service broker credentials (ADR-007) and a container per parse, which this milestone does not attempt.
10. **The worker holds only what it needs.** `WorkerSettings` has no field for the Gemini key or the internal API key; compose gives the
    `ai-worker` its own `environment` and no `env_file` (`ai-service/.env` holds the Gemini key). The shared `models` volume is mounted
    read-only in the `ai-service`, so the ai-service cannot alter the model. **Correction (M7 review): this does not stop a compromised
    worker from replacing it**, because the worker mounts the same volume read-write to download the model; the original wording above
    claimed more than the mount gives. Open risk, the owner has not yet decided (`docs/threat-model.md` R4); the fix is a read-only worker mount after the first
    download, or a model baked into the image. `scripts/check-compose.py` asserts the rest of this point.
11. **Invisible text is removed, not just flagged.** The Unicode tag block (U+E0000..E007F) spells ASCII that a person cannot see and a
    model may read. File names drop it (the walk is by code point: a UTF-16 unit check sees only surrogates and lets it through; line and
    paragraph separators go too). In the worker the scan decodes what the tag characters spell and scans that like visible text, flags the
    chunk with `hidden_text`, and stores and embeds only the visible text.
12. **Uploads in flight are bounded**, not only upload starts: 3 per user and 16 in all (`RateLimiting:UploadConcurrentPerUser`,
    `UploadConcurrentTotal`), held for the whole request because the form is buffered to disk while a slow body trickles in. A body that
    cannot be read as a form (too many fields or part headers, no boundary, truncated, a chunked body over the cap, a stalled client) is
    answered 400, 408 or 413 instead of a 500 with a stack trace. nginx adds `limit_conn`, `limit_req` and a body timeout on the upload
    location, keyed on the client address. They count every request on that path **except a GET or HEAD without a body** (the document list the page
    polls), because nginx buffers a body whatever the method is: counting POST only let a PUT or a GET with a body walk round the limit. The location's
    regex contains `{36}`, which nginx requires to be quoted. (Not run here: no nginx or Docker.)

## Consequences

- The size and signature rules are enforced in the Application layer (handler), so no other caller of the use case can skip them.
- A writer can still keep the single worker busy: each hostile upload now costs up to 60 s and a Manager may upload 20 a minute, so
  the backlog grows faster than it drains and honest documents behind it can be failed as `Ingestion.TimedOut` by the sweeper (a
  person can reprocess them). Lower the timeout (about 20 s), cap pending documents per user, or run a second worker.
- The global cap of 16 uploads in flight can be used up by 6 accounts that hold write access, when talking to the API directly
  (behind nginx the body timeout should prevent it; not run here). Kestrel's minimum data rate credits bytes already received.
- Invisible characters other than the tag block (variation selectors, U+3164, U+2800) survive in names and chunk text, and a
  chunk made only of tag characters becomes empty after stripping. M3 must strip invisible characters before building the prompt.
- On Windows `subprocess.run(input=...)` does not enforce the timeout while the write to a child that never reads is blocked
  (about 100 s measured); POSIX uses selectors and is unaffected, and the real child reads stdin first.
- PDF parsing is now bounded by wall-clock time and memory (decision 9). A child process costs about a second of start-up per document
  (Python plus pypdf); acceptable next to embedding. It does not stop a PDF that is merely slow to *embed*: that is bounded by the page
  and character caps.
- A scanned PDF without a text layer fails with `Pdf.NoText`; OCR is out of scope.
- Duplicate uploads are not detected: the same file uploaded twice is two documents and, in M3, duplicate chunks. A content-hash
  check per folder is a cheap follow-up.
- On Windows the file-mode step is skipped (the Docker image is Linux); the Linux CI job runs the test that asserts the modes. Files
  are 0644 and folders 0755 whatever the umask: `mkdir` applies the umask to the mode it is given, so the mode is set again after
  creating a folder (review round 1; the earlier text claimed this for folders without doing it).
- The storage root is normalised without a trailing separator (with `/data/files/` every path looked like it was outside the root, every
  delete was refused and still answered 204).
- The original file name stays in the broker queues, the dead-letter queues and the Qdrant payload while a document is indexed, and in
  the outbox until it is purged (7 days). It is not in the audit trail or the logs.
