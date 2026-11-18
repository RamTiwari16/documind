# Progress

Workflow per milestone: plan → tests first → build → verify → review → fix → record → report (spec 9.2).
Wait for "go" before starting the next milestone.

## Milestones

| # | Milestone | Status | Notes |
|---|---|---|---|
| M0 | Foundation | **done**, merged to main | `docs/plan/M0.md`; 2 review rounds, both reviewers APPROVE |
| M1 | Identity and RBAC | **done**, merged to main (local, not pushed) | `docs/plan/M1.md`, ADR-002..006; 9 review rounds, both reviewers APPROVE in round 9; backend only (the Angular login and admin screens are M4) |
| M2 | Documents and ingestion | **done locally, merged into `main`** (3 review rounds, both reviewers APPROVE; broker/Qdrant/nginx/image behaviour NOT verified: first CI run decides) | `docs/plan/M2.md`, ADR-007, ADR-008; written without Docker: everything that needs a real RabbitMQ, Qdrant server or image build is covered by tests that CI must run (see known gaps) |
| M3 | Ask with RAG | **done locally, merged into `main`** (3 review rounds, both reviewers APPROVE; real Qdrant, e5, Gemini, Ollama and nginx NOT verified: first CI or Docker run decides) | `docs/plan/M3.md` (incl. review rounds 1 and 2), ADR-010..012; chat module, SSE relay, RAG pipeline, streaming output filter, Gemini to Ollama fallback; nothing needing Docker has run (see known gaps) |
| M4 | Angular app | **done locally, merged into `main`** (5 review rounds, both reviewers APPROVE in round 5; the compose stack, nginx and ingestion then ran for real in Docker and passed a 26-check smoke test, the Playwright suite has not run against it) | `docs/plan/M4.md`, ADR-013..015; login, shell, folders, upload with live status, chat with streaming, Stop and citations, admin users / permissions / audit, safe markdown, guards; the sign-in, access and chat-client e2e tests ran for real in Chromium against the API on LocalDB; the stack was first run in Docker after the build (see "M4 close-out: first Docker run" in the known gaps) |
| M5 | Smart features | todo | |
| M6 | Tools and model routing | todo | |
| M7 | Evaluation and release | todo | |

## The 20 components

| # | Component | Milestone(s) | Done |
|---|---|---|---|
| 1 | System prompting | M3 | [x] |
| 2 | RAG | M2 (ingestion), M3 | ingestion [x] · retrieval, query embeddings, citations [x] (real Qdrant and e5 not run) |
| 3 | RBAC | M1 | [x] |
| 4 | User context | M5 | [ ] |
| 5 | Memory management | M5 | [ ] |
| 6 | Conversation history | M3, M5 | last-6-message window and follow-up rewrite [x] · summaries M5 [ ] |
| 7 | Prompt templates | M3 | [x] (versioned Jinja2, `StrictUndefined`) |
| 8 | Guardrails | M3 (basic), M5 (full) | basic [x] · full [ ] |
| 9 | Tool / function calling | M6 | [ ] |
| 10 | Intent classification | M5 | [ ] |
| 11 | Context management | M3 (basic), M5 (full) | token budget [x] · full [ ] |
| 12 | Response formatting | M4 (rendering), M5 | rendering [x] (DOMPurify allow-list, http(s)-only links, `[n]` buttons only for server-sent sources, ADR-014) · JSON-schema output M5 [ ] |
| 13 | Authentication | M1 (API), M4 (UI) | API [x] · UI [x] (token in memory, single-flight refresh, 401 recovery, ADR-013) |
| 14 | Authorization | M1 (API), M4 (UI) | API [x] (the internal key and context token for tools are M6) · UI [x] (guards, `canMatch` admin chunk, `has-role`; usability only) |
| 15 | PII protection | M5 | [ ] |
| 16 | Prompt injection protection | M2 (ingestion scan), M3 | ingestion scan and Admin flag [x] · delimiters, output filter, canary [x] |
| 17 | Fallback handling | M3 | [x] (Gemini retry, then Ollama; real providers not run) |
| 18 | Model routing | M6 | [ ] |
| 19 | Audit logging | M1 (auth events), M3, M6 | auth + permission events [x] · chat events and retention [x] · tool events M6 [ ] |
| 20 | LLM evaluation | M7 | [ ] |

M0 was scaffolding only. M1 delivers component 3 and the API halves of 13 and 14, plus the auth and permission part of 19. M2 delivers the
ingestion halves of 2 and 16 (upload, outbox, worker, Qdrant, injection scan, status, reprocess, delete).

## Decisions and deviations

- ADR-001: modular monolith plus a separate Python AI service (`docs/adr/001-...`).
- **M2 decisions:** ADR-007 (outbox, topology, **our own `x-attempt` counter because RabbitMQ 4.3 no longer counts `basic.nack` requeues**, document status,
  stuck-document sweeper) and ADR-008 (upload checks and order, storage, what each role sees, upload rate limit, parsing untrusted PDFs).
  Deviations from the spec, all recorded in the ADRs: `document.uploaded` also carries `fileName` (the Qdrant payload needs it); `OutboxMessages` has a
  `NextAttemptAt` column and `Documents` a `rowversion`; the PDF extractor is an adapter (`adapters/extraction`) so `core`/`services` never import pypdf;
  `sentence-transformers` and `torch` are an optional `embeddings` extra (torch from the CPU wheel index: the default Linux wheel adds about 3 GB of CUDA
  libraries); Documents reaches Folders only through contracts (`IFolderAccessService` moved to `Contracts.Folders`, the folder authorization filter to
  `Api.Security`).
- **ADR-009 (after M2): the HTTP layer is MVC controllers, not Minimal APIs.** Same URLs, bodies and status codes; the endpoint filters became resource filters/attributes; `IEndpointModule` is gone and test-only endpoints are probe controllers. Branch `refactor-api-controllers`.
- **M3 decisions (ADR-010..012):** chat turns stream as SSE (`meta`, `token`, `citations`, `done`, `error`); the .NET relay re-checks every cited document against the caller's readable
  folders and settles each turn exactly once (assistant message + audit row in one save); an `error` after tokens means "discard what was streamed" and a fixed fallback text is stored; the output
  filter is incremental (the same text gives the same output however it is cut into pieces) and a CommonMark parser is its test oracle; the audit row stores ids, counts, flags and timings, never question or answer
  text (ADR-012, no PII masking until M5); a chat is private to its owner (404 for others, Admin included). Models are configuration only (no default in code).
- Angular **22** (spec says 20+; 22 is current stable). TypeScript 6, Vitest, ESLint 10, `eslint-plugin-boundaries` 7.
- xUnit **v2** (2.9.3) rather than v3: widest compatibility with coverlet and Testcontainers on the .NET 10 SDK.
- `IClock` and `ICurrentUser` are deferred to M1 (first real use); M0 ships only what something uses. NSubstitute is
  pinned but not referenced until M1 for the same reason.
- **Application depends only on Domain and `Microsoft.Extensions.DependencyInjection.Abstractions`**, not on the ASP.NET
  Core framework (enforced by `Application_depends_only_on_Domain_and_the_DI_abstractions`).
- Modules never reach into each other's namespaces in **any** layer; they talk through `DocuMind.<Layer>.Contracts.<Module>`.
  Enforced by `ModuleBoundaries` (fixtures prove it fails for same-layer and cross-layer violations).
- **`shared/` must not import `core/`** (lint-enforced). The `has-role` directive (M4) therefore reads the role through an
  injection token that `shared/` defines and `core/auth` provides, instead of importing the auth service.
- The AI service is **default-deny**: a pure-ASGI middleware requires `X-Internal-Api-Key` on every HTTP request and
  WebSocket handshake except `GET /health`, before any body is read. Tested against the real `create_app()` with
  deliberately unguarded HTTP and WebSocket routes.
- **Secrets are empty in both `.env.example` files** so compose and the AI service refuse to start until real values are
  set (no public example password can ever run). `INTERNAL_API_KEY` must be 32+ characters.
- Compose: seven networks, one per pair that must talk (`edge`, `data`, `messaging`, `ai`, `llm`, `search`, `ingest`), so
  the AI service is reachable only from the API and its own backends (Qdrant, Ollama); Qdrant requires an API key with
  CORS and telemetry off; our containers drop all capabilities and set `no-new-privileges`; the frontend runs as non-root
  nginx on 8080; every host port binds to 127.0.0.1. `scripts/check-compose.py` asserts all of this (32 invariants since M1) and
  CI runs it against `docker compose config`; it was mutation-tested here (extra network, 0.0.0.0 port, missing key).
- Ollama stays published on `127.0.0.1:11434` because spec 4.1 lists it as a dev port; it is profile-only and has no
  document data.
- Angular critical-CSS inlining is **off** in production: it emits an inline `<script>` that the CSP (`script-src 'self'`)
  blocks, which would leave styles stuck at `media="print"` as soon as `styles.scss` is non-empty.
- Dev proxy: `ng serve` proxies `/api` to `http://localhost:5080` (`frontend/proxy.conf.json`).
- JSON logging is set up by the uvicorn factory (`app.main:create_app_from_env`) so uvicorn's own startup lines are JSON too.
- Python coverage is measured over all of `app/` (98%). Narrow to `core` + `services` (target 85%) in M2/M3 when those
  packages have code. .NET coverage measured in M0: Domain 94.1% lines, Application 100% (target 80%). No .NET/Angular
  coverage gate yet: add thresholds when real code arrives.

- **M1 (details in ADR-002..006):** HS256 access JWT (15 min) whose `sstamp` claim is checked against the user's security stamp
  on every request, so role changes and ended sessions apply at once; rotating refresh token (hashed, family, `rowversion`) in an
  HttpOnly/Secure/SameSite=Strict cookie with an Origin check; lock-out stops new tokens but never ends a live session; Admin has
  implicit access to all folders, effective write needs Manager + a Write grant, an unreadable folder is a 404 (no existence oracle);
  every handler is wrapped in an authorization + validation decorator and structural tests enforce it; audit rows are staged and saved
  with the change; integration tests use a real SQL Server (LocalDB here, Testcontainers in CI), never an in-memory stand-in.
- M1 additions to the spec's endpoint list (needed by the M4 admin screens, fully tested): `GET /api/folders/{id}` and
  `GET /api/folders/{id}/permissions`. `GET /api/admin/audit` ships in M1 (spec 4.7) with filters and paging.
- M1 deviations from the plan text: `FolderPermission` is named `FolderGrant` in code (analyzer CA1711 reserves the suffix); the table is
  still `FolderPermissions`. `AuditLogs` has a `Details` column (not in spec 4.6) for masked event details; the chat columns
  (Intent, Model, TemplateVersion, tokens, ...) arrive with M3. Application now references `Microsoft.EntityFrameworkCore` and
  FluentValidation (the architecture test's allowlist says exactly that). A locked-out user cannot refresh but the refresh family is
  kept (plan A2 said "cannot refresh", unchanged; revoking the family on lock-out would let anyone end a victim's session).

- **M4 decisions (ADR-013..015):** the access token lives only in memory and a reload restores the session from the refresh cookie; refreshes share one request (409 retried once, a 401 replays once, the bearer goes only to this app's `/api/`); guards and `has-role` are usability only and the e2e test shows the API itself answering 403 to a Viewer;
  answers are markdown, then DOMPurify (short allow-list, http(s)-only links with `noopener noreferrer`), then citation **buttons made from the DOM and only for sources the server sent**, never `innerHTML`; the answer stream is `fetch` + `ReadableStream`
  with Stop by abort, an interrupted stream becomes an error, and an `error` after tokens discards the partial text and re-reads the stored messages; the API contract is an OpenAPI snapshot produced by a test (behind `OpenApi:Enabled`, off by default) that
  orval turns into the Angular client, with CI failing on any drift. The chat state lives in a **wrapper component**, not a route provider (route injectors are never destroyed, which leaked one user's conversation to the next). Deviations: ngx-markdown is used only as the parser (the renderer is ours); `marked-katex-extension` is declared external because `ng serve` could not build it (the reviewer's narrower `prebundle.exclude` was tried and does not fix it); Angular Testing Library is not used (plain `TestBed` and Vitest).

## M0 security carry-over: what M1 did with each item

| Item | Status |
|---|---|
| Least-privilege SQL login (not `sa`) | **Done**: `sqlserver-init` + `docker/sqlserver/init.sql` (verified on a real SQL Server engine: `db_owner` of DocuMind only, not sysadmin, idempotent); `check-compose.py` enforces it. The compose stack itself is unrun (no Docker). |
| Trust the SQL Server certificate explicitly instead of `TrustServerCertificate=True` | **Deferred to M2**: needs a running container to produce and mount a certificate. Today: `Encrypt=True;TrustServerCertificate=True` on the isolated `data` network (api + init job only). |
| JWT key and seed-password guards, `${VAR:?}` in compose | **Done**: the API refuses to start on a missing, short (< 32 bytes), placeholder or low-entropy key; compose refuses to start without any new secret; seeding rejects policy-breaking passwords without printing them. |
| `ForwardedHeaders` trusting only the Docker network, restricted `AllowedHosts` | **Done**: forwarded headers trusted only from the frontend's fixed address (`/32`, pinned `edge` subnet); `AllowedHosts` lists named hosts. |
| Security headers on the API, `no-store` on auth responses, Permissions-Policy | **Done** (all `/api` responses are `no-store`). |
| TLS termination ADR | **Done**: ADR-004. |
| Per-route request size limits | **Done**: 64 KB default for `/api` in the API and in nginx (`/api/` and the chat route), overridable per endpoint through request-size metadata; M2 adds an nginx location for the upload with its own 21 MB limit. |
| Python log masking filter | **Deferred to M3** as the item itself says ("before M3"): no Python code logs secrets today. |
| gitleaks, `npm audit`, `pip-audit` in CI (+ `dotnet list package --vulnerable`) | **Done** (CI only; `npm audit` and `pip-audit` were run locally and pass at the configured thresholds; gitleaks could not be run locally). 19 *moderate* npm advisories remain in dev tooling (typescript-eslint chain); the CI gate is `high`. |
| M2: `qdrant_api_key` in `Settings`, split worker settings, `files-data` ownership | **Done** in M2 (`WorkerSettings`, no env_file for the worker); `files-data` ownership still needs a Docker run to verify. |

## Known gaps / follow-ups

- **M1, expired refresh-token rows are never purged** (they only accumulate). Add a periodic cleanup when a background-job host exists (M2).
- **M1, no refresh grace window:** two tabs refreshing at once look like token reuse and sign the user out (ADR-002). The Angular client (M4) must refresh through a single flight.
- **M1, one query per authenticated request** for the security-stamp check; revisit with caching if M3 streaming makes it hot.
- **M1, audit retention setting** (component 19) is not built yet; it arrives with the rest of audit in M3. Until then anonymous callers can still add `auth.login_failed` rows at the login rate limit (10 per address per minute); refreshes with unissued tokens write nothing. Authorization denials (403) are not audited and the request log carries no user id, so a denial is only visible as a status code in the log.
- **M1, no password change / reset, no deactivate, no unlock, no revoke-all-sessions.** The only lever an Admin has after a credential theft is a role change (which rotates the stamp and ends sessions). Seed and Admin-set passwords are permanent, and the `Seed__*Password` values stay in the API container's environment. Schedule: Admin reset-password / unlock / deactivate / revoke-sessions use cases with the M4 admin pages, before M7. Related accepted trade-off: lock-out is per account (ADR-002), so someone who knows an email can keep password sign-in locked for it; existing sessions are unaffected.
- **M1, a leftover Write grant revives on re-promotion** (ADR-003). Reason it is not fixed: the Identity module must not touch Folders tables; the effect is Admin-only and visible in the permission list.
- **M1, rate limiting depends on a correct client address** (ADR-004): behind a TLS terminator nginx needs `real_ip` configured, or all clients share one bucket (one abuser could lock everyone out of login). Documented as an operational requirement; not verifiable without a deployment topology.
- **M1, the runtime SQL login is `db_owner`** (it must migrate at start-up). A compromised API could edit or erase audit rows at SQL level. Longer term: separate migration and runtime logins, and an append-only audit table. The password is substituted textually into `init.sql`, so it must not contain a quote (documented in `.env.example`).
- **M1, dev databases created before the round-1 fixes must be dropped** (`docker compose down -v`, or drop the DocuMind database / LocalDB test databases): the initial migration was regenerated (new `FamilyStartedAt` column) instead of stacking a second one, because nothing had shipped.
- **M1, an access token issued just before the 30-day session cap can outlive it by up to 15 minutes** (stateless tokens; ADR-002). Not clamped because the token service does not know the family.
- **M1, the login gate is per API process** (ADR-002): with several instances the guess budget can exceed five by at most the number of instances. A flood of attempts against one account also delays other attempts on it (each hashes, then queues for a few milliseconds); the per-address rate limit and the lock pre-check bound it, and it is the same per-account denial of service the lock-out itself allows.
- **M1, login timing residual:** on an idle machine a simultaneous pair differs by about 10 to 16 ms (sequential 4 to 8 ms) between an existing account and an unknown or locked one because the paths run 5 or 6 / 5 / 3 statements. Under CPU contention (API and SQL Server on a busy shared host) the gap measured 100 to 250 ms, and `LoginTimingTests` can then fail for real. Accepted for M1 (ADR-002); possibly wider over a networked TLS SQL Server (compose), which could not be measured without Docker. Remedies if it matters: equal statement counts or a response floor for failed logins (a floor leaks again once the host saturates).
- **M1, a sustained flood of aborted authenticated reads can still drain the connection pool** (round-8 security review): with about 800 aborted reads per second (60 workers) against one locked user row, on a database with read-committed snapshot off (the compose default), the pool of 100 filled and other users got 500 after the 15 s pool timeout on LocalDB; it recovered at once when the lock was released. A burst of 300 abandoned reads is handled (other users 300 of 300 OK, 0 Error events, in 7 of 7 runs). Not a regression (the previous commit was worse), cause of the slow cancel processing not established (probably single-scheduler LocalDB). It needs a signed-in client and a stalled row, and only login and refresh are rate limited: put a limit or concurrency cap for authenticated endpoints in the M7 threat model and re-check on a TCP SQL Server.
- **M1, aborted heavy admin reads can stall:** on LocalDB aborted `/api/admin/users` and `/api/admin/audit` list reads sometimes ran about 25 s (SQL Server queued them for a memory grant and did not interrupt the wait) and in one run drained the pool (97 5xx). Pre-existing, admin-only, not seen for ordinary reads. Not caused by M1's changes; the user list also loads the whole `AspNetUsers` row (including the hash) to map profile fields, a narrower projection would shrink the grant. Re-check on a TCP SQL Server; consider a lower command timeout and a narrower projection.
- **M1, test-code follow-ups (round-9 NITs, none blocking):** `ErrorsSince` and the wait-for-request-log helper are duplicated across `SessionCheckFaultTests`, `ClientAbortTests` and `LogIsolationTests` (move them to a shared `Support` helper); `LogIsolationTests` disposes its second factory without `try/finally`; the drain loop in `AbandonedSessionCheckTests` awaits without a bound (reached only after its 3 s assertion passed); `ErrorsSince(...).ShouldNotBeEmpty()` in `SessionCheckFaultTests` adds nothing beyond the 500 assertion (any 500 already writes an Error request-log line); the properties "an aborted request ends as 401", "a cancellation not from the client stays a fault" and "a fault after the client left stays a 500" are each pinned by exactly one test. With `preserveStaticLogger: true` a stray static `Log.*` call in `src` would be silent (none exists): consider an architecture test that bans the static `Serilog.Log` API. One login returned 500 about 4 s after the database came back from OFFLINE in a security probe (probably a stale pooled connection; not reproduced in two retries on either build).
- **M1, hash-cost window:** the iteration count is not an operator setting. After a code change that raises it, an account not yet upgraded (it upgrades on its owner's next login) verifies faster than the new-cost dummy hash (measured 88 ms against 206 ms at 300,000 iterations), so such an email can be told apart from an unknown one until then. Accepted (ADR-002).
- **M1, unverified on a real server:** everything ran on LocalDB over named pipes on one machine; 14 to 17 of about 2,400 aborted admin reads finished only after about 25 s in one mixed run (probably LocalDB stalling under CPU saturation, not reproduced on fresh instances). Re-check against a TCP SQL Server (compose) with real browser aborts and nginx in front.
- **M1, `UserAccount.IsLockedOut`** is set in a few places and read nowhere in production code (a leftover of the lock-aware refresh design); remove or use it when the Admin unlock lands (M4).
- **M1, cosmetic:** a refresh cookie longer than 256 characters gets 400 from the validator, not 401 (no information leaks).
- **M1, cosmetic:** an anonymous POST with `Content-Type: text/plain` gets 401 instead of 415 (default-deny answers first); `POST /api/admin/users` returns a `Location` for a GET-by-id route that does not exist.
- **M1, Actions are tag-pinned, not SHA-pinned** (unchanged deferral).
- **M1, OpenAPI/Scalar** are not added yet (the Angular client generator needs them in M4).
- **M1, unverified here (no Docker):** the `sqlserver-init` service, the pinned `edge` subnet, the compose `depends_on: service_completed_successfully`, Testcontainers, the gitleaks image and the new CI smoke test. The SQL script and every shell step were run or syntax-checked locally; CI is the first real run.

- **Docker Desktop was not installed until after M4 was built (it is now: see "M4 close-out: first Docker run" below).** Until then `docker-compose.yml` and the four Dockerfiles had never been run here. The
  backend `dotnet publish` step and the Python `uv sync` / `npm ci` steps were replayed outside Docker and pass; CI's
  `docker` job (validate, build, `up --wait`, smoke tests) is the first real run. Install Docker Desktop before M2.
- `gh` is not installed; there are no PRs, branches are merged locally.
- `ai-worker` is an idle placeholder (`app/worker.py`); the RabbitMQ consumer arrives in M2.
- Not applied (cannot be verified without Docker): `read_only: true` root filesystems, base-image digest pins and Action
  SHA pins. Dependabot is configured (including `docker-compose`). Revisit in M7 (the nightly eval job gets the
  `GEMINI_API_KEY` secret and must run only on `schedule` / `workflow_dispatch`).
- M2, verify with Docker: the shared `files-data` volume must be writable by the API user. The api image creates
  `/data/files` owned by `$APP_UID`; the AI containers mount it read-only with `nocopy` so they cannot seed root
  ownership. If a fresh volume still comes up root-owned, add a one-shot init service that chowns it.
- `client_max_body_size 21m` applies to every `/api/` route (not only uploads); set per-route limits in M1/M2.
- Starlette deprecation warning about `httpx` in `TestClient` (`httpx2`): check licence, then migrate.
- npm 11 blocked the install scripts of `lmdb` and `msgpackr-extract` (Angular build cache). The build works without them.
- The product README, `docs/architecture.md` (Mermaid) and `docs/threat-model.md` are M7 deliverables; the README is a stub.

- **M2, NOT verified on this machine (no Docker; written, reviewed and mutation-tested, but never run):** a real RabbitMQ (that aio-pika and RabbitMQ.Client
  declare the queue arguments compatibly, that a reject reaches the `.dlq`, the mandatory-publish return, publisher confirms, the three-attempt retry through
  `x-attempt`), a real Qdrant server (only qdrant-client's local mode ran: the real adapter code, no server), the real e5 model with torch from the CPU index,
  the image build with the `embeddings` extra, the compose wiring and the nginx upload location, the Linux file-mode test and the symlink test. They are covered
  by `RabbitMqBrokerTests`, `DocumentBrokerRoundTripTests`, `tests/integration/` (Python), the CI job `ingestion-integration` and the CI ingestion smoke test.
  **None of those has run once; the first CI run is the real verification of M2's broker and container behaviour.** Expect to fix something there.
- **M2, the PDF child is a resource limit, not a security boundary** (ADR-008): same user as the worker (on Linux it could read the worker's environment through `/proc`),
  unbounded output, a grandchild survives the timeout kill, and on Windows the timeout is not enforced while stdin is blocked. A writer can still occupy the single worker for up
  to 60 s per upload (20 uploads a minute): honest documents behind them may be failed by the sweeper (reprocess works). Lower timeout, per-user pending cap or a second worker.
- **M2, small items from the round-3 reviews, none blocking:** a hostile child that prints deeply nested JSON raises an uncaught `RecursionError` in the sandbox parent (the handler retries it
  three times and nothing crashes; catch it and `MemoryError` as `Pdf.Unreadable`); `check-compose.py` "no service runs as root" only sees an explicit `user:` (an image that defaults to root
  is not detected) and the Docker-engine check only matches `docker.sock`.
- **M2, invisible characters other than the tag block** (variation selectors, U+3164, U+2800) are not stripped; an all-tag chunk becomes empty; the scan misses homoglyphs. M3 strips before prompting.
- **M2, PDF parsing is bounded by time and memory** since review round 1 (child process, killed after 60 s, 2 GiB cap on Linux; ADR-008). Not
  run in a container here: the Linux memory cap (`RLIMIT_AS`) is untested on a real kernel, and the child is started with `python -E -m app.adapters.extraction.child`
  from the app folder, which only the CI docker job exercises.
- **M2, one shared broker login** (an administrator) for the API and the worker (ADR-007). Per-service broker users and a signed upload message are the fix, for M7.
- **M2, found in review and recorded, not fixed:** `Documents` reprocess and delete have no rate limit (a writer can queue a reprocess of every document);
  Kestrel's minimum data rate credits bytes already received, so a slow trickle is bounded by the concurrency cap (3 per user, 16 in all) and nginx's
  body timeout, not by a hard deadline; a redelivered `document.ingested` writes one more audit row; the e5 model is downloaded without a pinned
  revision into a volume the worker can write; file names are returned unescaped in JSON (M4 must escape them when rendering).
- **M2, two workers can race an upload against the delete that follows it**, leaving points of a deleted document in Qdrant (ADR-007). M3's retrieval must
  confirm that a cited document exists and is Ready.
- **M2, no duplicate detection** (same file twice = two documents = duplicate chunks in M3); **no OCR** (a scanned PDF fails with `Pdf.NoText`); the injection scan
  is pattern based (English, two Hindi samples), false positives are accepted and false negatives certainly exist: it makes attempts visible, it is not a defence.
- **M2, file housekeeping:** if removing a file after a committed delete fails it is logged and the file stays; `.incoming/` is never swept after a crash.
- **M2, the chunk size is an estimate**: 4 letters or spaces per token, 2 non-ASCII characters, 1 digit or punctuation mark (ASCII). It was measured in review round 2 against the real e5
  tokenizer (`tokenizer.json` of `intfloat/multilingual-e5-small`, with the `passage: ` prefix) on generated text: before the change tables reached 569 tokens and URLs 637 (the model silently
  drops everything after 512); after it English, Hindi, tables, digit runs, URLs, hex, code, punctuation and mixed text stayed under 512 (largest 485). **Not covered** (round-3 measurement):
  random lowercase strings (email lists up to 703, base64 up to 1016) and non-Latin, non-Devanagari scripts (CJK, Arabic, Cyrillic, Thai, emoji, accented Latin: 659 to 990), roughly 1 token per
  character, so those chunks exceed 512 and lose their tail (retrieval quality only). The fix is to count with the real tokenizer in the worker (the model is loaded there anyway). Also, a
  digit-heavy document now yields up to twice the chunks (about 11,000 from 5 M characters) and the embed step has no wall-clock bound: a per-document chunk cap or embed timeout. Generated text,
  not your documents: re-measure on real ones.
- **M2, `rowversion` conflicts for Documents:** delete and reprocess start again after losing a race (3 attempts, unit tested with a scripted failure); no
  test provokes the real SQL Server conflict through the API, and a persistent conflict still answers 409 through the M1 handler.
- **M2, the upload rate limit is per API process** (like the login gate), and `Documents:BackgroundJobs` (dispatcher, sweeper) would run in every instance of a
  scaled-out API: duplicates are harmless (idempotent) but wasteful.

- **M3, NOT verified on this machine (no Docker):** a real Qdrant server (payload filter by folder, scores), the real e5 model (query embeddings and the retrieval score threshold), real Gemini and Ollama
  (`google-genai` 3.3.0 was checked against its installed sources and the official reference, not run), the nginx SSE route (buffering off), compose wiring of Ollama and `HF_HUB_OFFLINE`. The cross-service
  path was run end to end locally (real .NET API on LocalDB against the real Python app with a fake model and an in-memory store, over real HTTP). **The first CI or Docker run is the real verification.**
  On a fresh `docker compose up` the first question can fail until the worker has downloaded the embedding model (the AI service no longer crashes on that; README says so).
- **M3, `RETRIEVAL_SCORE_THRESHOLD` (0.78) is a starting value, not a measurement**; the M7 evaluation tunes it. Model names are empty by default (the service refuses to start with a Gemini key and no names).
- **M3, deferred on purpose:** (a) the AI service should use a **read-only Qdrant key** (it only searches); Qdrant's read-only permission could not be verified without a running Qdrant. (b) A pre-token
  **`sources` SSE event** (document ids of every chunk in the prompt, checked before the first token is forwarded) would make the .NET citation gate preventive for the streamed text too; it adds a field to
  the pinned contract and needs the owner's decision. Today the gate is preventive for metadata, stored message and history, and only detective for streamed text (ADR-011).
- **M3, for the M7 threat model:** stored chat history stays readable to its owner after a folder grant is revoked; the output filter does not remove bare e-mail addresses, `mailto:` text or bare domains; a
  Manager with Write on a readable folder can plant text that the model will see (the filter, delimiters and citation gate bound what it can do, they do not make it harmless).
- **M3, Angular (M4) must:** render answers through a sanitiser (DOMPurify), allow only links whose href starts with `https://` or `http://` after trimming (so `//host` and a backslash host are refused), open
  links with `rel="noopener noreferrer"`, never rewrite `[n]` markers by string replacement, and escape file names (ADR-011).
- **M3, small items:** the audit purge skips a round when the clock is more than 5 minutes behind the newest audit row; users who can read more than 500 folders get the first 500 (flag `allowed_folders_truncated`);
  the question limit is counted in UTF-16 units in .NET and code points in Python (safe direction); the `RECITATION` finish reason is treated as a cut-short answer; a start-up warning says when the settings allow a
  silence longer than the API's 4-minute idle limit (Ollama alone does: 398 s worst case); only **Ready** documents can be cited (M2's note about retrieval confirming Ready is done in the .NET gate, not in retrieval), so while a document is being reprocessed a question whose best chunks come from it is blocked (`citation_document_not_ready`) instead of answered from the others; the fix is a status in the Qdrant payload and a filter in the AI service (follow-up).
- **M3, the budget estimate** (4 characters per token) is the same rough estimator as M2's; `OLLAMA_NUM_CTX` must be at least 1.2 times the sum of the `BUDGET_*` values (checked at start-up).

- **M4, still not verified (nginx and the compose stack did run, see "M4 close-out: first Docker run"):** the new Playwright step in the CI `docker` job and the e2e suite against the compose stack (it ran only against the dev server), "a document becomes Ready" in the browser,
  and a real answer from Gemini or Ollama (the e2e chat answer is a scripted event stream unless `E2E_REAL_LLM=1`). What did run for real: the .NET API on LocalDB behind the Angular dev server, driven by 16 Playwright tests in Chromium
  (sign-in, `returnUrl`, reload and sign-out, no token in storage, cookie flags, Viewer and Manager restrictions with the API's real 403, the admin pages with real data, upload and delete, the chat client with scripted answers, hostile output in a real DOM).
- **M4, scheduled but NOT built: Admin unlock, password reset, deactivate and revoke-sessions** (the M1 note says "with the M4 admin pages, before M7"). They need new backend use cases, endpoints and audit events that are not in the spec's M4 row, so the admin pages are users (list, create, change role), folder permissions and the audit log only. Needs a decision: do them now, or as their own step before M7.
- **M4, known limits (ADR-013, ADR-014):** a sign-out or session end is not broadcast to other tabs; the token is refreshed on a 401 rather than before it expires; a citation click highlights the source under the answer (there is no document viewer endpoint); a chat shows its first 200 messages and the chat list its first 50; the permission editor and the audit filter offer the first 200 users; the client's 20 MB upload hint is a constant while the server limit is configurable (the server's answer is what is shown); the audit table shows no tool calls until M6; Angular's sanitiser logs a console warning for each URL it strips (dev mode).
- **M4, residual risks and decisions for the owner (from review round 1):** (a) answers may contain clickable `http(s)` links (a hostile document can ask the model to end with `www.evil.test/c?d=<the question>`; the backend filter lets bare domains pass); each link is followed by its host in text, and rendering every link as plain text is a one-line change (ADR-014 point 8): decide. (b) The permission editor saves the whole set; it now re-reads the grants first and refuses to save over somebody else's change, but there is still a short window between that read and the PUT (a version/ETag on the endpoint would close it). (c) Sign-out is not broadcast to other tabs (refresh is coordinated by a Web Lock, sign-out is not). (d) The client does not cap the size of a streamed answer or time out a stream that never ends (the server bounds both). (e) `img-src data:` stays in the nginx CSP (`object-src 'none'` was added); the Actions are pinned by tag like the existing jobs. (f) `e2e/` is type-checked and formatted but not ESLint-checked; `ComposerComponent` uses `model()` in `ui/` (input and output in one).
- **M4, residual after round 3:** (1) in a folder longer than one page, a document uploaded in this visit and then deleted by somebody else stays in the list until reload (a poll that saw only part of the list cannot say it is gone; the one-page case is handled); (2) markdown of 7,800 to 8,000 characters made of pathological nested emphasis costs about 0.6 s of main-thread time per repaint in Chromium (measured by the security reviewer; the 8,000-character cap bounds it; it freezes only the viewer's own tab while that answer streams; lower the cap or skip rich rendering while streaming if it matters); (3) a discarded stale refresh or logout answer still has its `Set-Cookie` applied by the browser (ADR-013: no data crosses accounts; the worst case is a sign-out at the next 401); (4) the CI tooling audit shows the picomatch advisory as a failed non-blocking step on every run until a fix exists (a critical advisory fails the build); an allow-list by advisory id with a review date would be tidier.
- **M4, nginx (history):** two bugs in `frontend/nginx.conf` were found by reading it against nginx's documentation (the unquoted `{36}` regex, present since M2, and the upload limits' key). nginx **first loaded the file on 2026-11-18** (the container started, served the app, proxied `/api/` and `/health`, and an upload through it worked). Still not exercised by any test or run: the upload limits' behaviour (429 under a flood, the 22 MB cap, the body timeout) and the SSE route with a real answer. The CI `docker` job stays the independent check.
- **M4 close-out: first Docker run (2026-11-18, Docker Desktop 29.9.3, Compose 5.7.0, 8 GB for the VM).** This supersedes the "not verified (no Docker)" notes of M1 to M4 for the items below. `docker compose build` built all four images; `up -d` started eight services (SQL Server, Qdrant, RabbitMQ and the AI service healthy, `sqlserver-init` exited 0, API, worker, nginx up) with a local override that publishes the frontend on 4201 because 4200 was taken by another program on this machine (the override lives outside the repo; the API's origin check compares `Origin` with the forwarded Host, so it needs no CORS change). A local copy of the CI auth and ingestion smoke tests, run through nginx, passed **26 of 26**: 401 without a token, wrong password 401, sign-in with an HttpOnly refresh cookie, Admin 200 and Viewer 403 on the admin endpoints, the Viewer sees only Public Circulars, `/health` 200 with `nosniff`, Qdrant refuses a call without its key, a clean and a prompt-injection PDF uploaded through nginx both reach Ready through the real worker with the real e5 model (downloaded on first run), the injection flag is shown to the Admin and hidden from the Viewer, the points are in Qdrant, a non-PDF named `.pdf` is refused (400), a Viewer upload is 403, delete is 204 and the worker removes the points. Verified for the first time: the Dockerfiles, `sqlserver-init` (least-privilege login) and `depends_on` ordering, the pinned `edge` subnet, the shared `files-data` volume (the API writes, the worker reads), RabbitMQ topology and the outbox, Qdrant with its API key, the e5 model download into the `models` volume, nginx loading the config. **Not covered:** a chat answer (no Gemini key and no model names in `ai-service/.env`; the service logs "chats will fail"), the Ollama profile, the Playwright suite against the stack, the nginx upload limits and the SSE route, `scripts/check-compose.py` (needs PyYAML), `nginx -t` as such (the container started, so it loaded the file). Resource use at idle: about 3 GB (worker 1.2 GB with the model, SQL Server 1 GB, AI service 0.55 GB, API 0.17 GB); images: AI service and worker 2.17 GB each, API 461 MB, frontend 91 MB.
- **M4 close-out, found by that run (not fixed):** (1) **start-up race:** `OutboxDispatcherJob` queried `OutboxMessages` about two seconds before the migrations had run and logged two `SqlException` errors (Invalid object name); it retried and recovered once the migrations finished, but the job should start after them. (2) **ASP.NET data-protection keys are not persisted** in the API container (warning 60 and 35 at start-up): anything protected with them is lost when the container is recreated; what depends on them has not been checked; do that before M7. (3) **Machine note:** Docker's `resources\bin` is not on PATH in agent shells, and `docker pull` and `docker build` fail with "docker-credential-desktop not found" until it is; `CLAUDE.md` says so.
- **M4, residual after round 5 (all MINOR or NIT; both reviewers APPROVE, none blocks):** (1) the upload location's controls are not pinned by a test (`limit_conn uploads_open 6`, `limit_req zone=uploads_rate burst=10 nodelay`, `client_max_body_size 22m` here and 64k elsewhere, `client_body_timeout 30s`, `X-Forwarded-For $remote_addr`); (2) the exemption test should assert the map holds exactly `default` plus one entry; (3) the CSP test should read from `nginx.statements`; (4) the nginx tokenizer ignores `\"` and strips `#` inside quotes; (5) the empty-key exemption has an HTTP/2 caveat, and an intermediary that adds `Content-Length: 0` to a GET would put the status poll into the counted budget; (6) `pendingSignOuts` is incremented before the pipe, and an unhandled rejection after a failed trip to `/login` is not pinned by a test; (7) **security MINOR-1:** after an explicit sign-out, a failed navigation to `/login` leaves the previous user's page on screen, and a later stale redirect carries `returnUrl` (idea: remember the explicit sign-out, omit `returnUrl`, and hard-load `/login` through an injectable `window.location.assign` wrapper); (8) an instant reload right after Sign out can cancel the logout request.
- **M4, small items:** `OpenApi:Enabled` is off in compose and production on purpose (Scalar and the document are for Development and the test host); the e2e suite signs in about 17 times and the API allows 10 a minute, so `signIn` waits out a 429 (the first CI run takes a few minutes longer for it); `npm audit` shows nine moderate advisories, all in the ESLint toolchain and none in a package M4 added; Playwright downloads a Chromium build for the tests only.

## Review log

- M4 round 1 (both reviewers CHANGES REQUIRED, independently reproduced the same BLOCKER): **the chat store was provided in a route's `providers`, which Angular never destroys**, so after a session ended and another user signed in on the same tab, `/chat/<id>` showed the first user's conversation without asking the server, and a streaming answer kept running after leaving `/chat`. Fixed by a `ChatShell` wrapper component; two route-table tests fail against the old design. Also fixed: every finished answer was re-rendered on every streamed token (repaint now depends on the values); the spec's 80% coverage target was unmeasured (now measured and enforced: 97% statements and lines, 96.7% functions, 92% branches for `core/` and `data-access/`); a refresh finishing after sign-out revived the session (generation counter); two tabs could present one refresh token (Web Lock); a start-up refresh with no timeout; a failed sign-out looked like a success (now warned, with a retry); marked overflowing its stack or 170 nested quotes blanking or crashing the answer (plain-text fallback with caps); link destinations shown; the permission editor overwriting another Admin's change (re-read before save); stale list responses, upload/poll races, an unbounded upload queue, GUID checks on ids from the address bar, a Stop that did nothing while the chat was being created, a refused send leaving its bubbles behind, a loading bar that never stopped; CI: only the three demo passwords reach the browser tests, traces off in CI, report only, 3-day retention; `OpenApi__Enabled` set in `launchSettings.json` (the docs claimed Development had it); `object-src 'none'`; Scalar's CDN fonts off; the lazy-loading claim for the markdown libraries made true (`provideMarkdown()` moved into the chat shell; the initial bundle fell from 379 kB to 320 kB) and its build test fixed (the first version passed vacuously because a regex had a stray control character). Rejected: `prebundle.exclude` instead of `externalDependencies` (tried, the dev build still fails). Numbers after the fixes: Angular 664 tests in 36 files, 31 architecture tests, 6 build checks; Playwright 16 passed + 1 skipped (real model), re-run against the API on LocalDB; lint, prettier, `tsc` on e2e and the generated-client check clean; backend `dotnet format` clean and the 9 OpenAPI tests pass.
- M4 round 2 (narrow check of the round 1 fixes; both CHANGES REQUIRED, no BLOCKER; the independent reviewer confirmed the BLOCKER fix by mutation, the security reviewer re-ran its cross-user reproductions in the production build and got clean results): **a session was tied to sign-out but not to sign-in or to the request that started it**. Reproduced in the production build: a late start-up refresh (the new 10-second timeout made it reachable) overwrote a later sign-in; a late 401 after a failed sign-out started a refresh that signed the client back in; a request made for one user was replayed with the next user's token; a refresh could turn a tab into another account. Fixed by one **epoch** (ADR-013): bumped by sign-in, sign-out, an account switch and a start-up timeout; a refresh or a request from an older epoch is neither applied, refreshed for, nor replayed; 14 tests, two mutations each caught. Also: sign-out forgets the session at once and the request has an 8-second limit; a stale poll no longer hides a just-uploaded document or revives a deleted one; a link with an address a browser cannot use becomes text; the model's `title` on a link is dropped; the destination label is bidi-isolated; the render cap is 8,000 characters; one sign-out retry at a time; a permissions save that belongs to a screen that is gone sends nothing; the e2e helper and CI no longer print or keep the typed password (`::add-mask::`, redacted error); the nginx CSP is pinned by a test; `setHTMLUnsafe`, `parseHTMLUnsafe` and `srcdoc` joined the lint rule; stale docs, the duplicate GUID regex and ADR numbering fixed. **`npm audit --audit-level=high` now exits 1** because of a new high advisory in the build tooling (picomatch ReDoS, no fix; shipped dependencies are clean): CI gates on `--omit=dev` and reports the tooling as non-blocking (owner decision, `docs/dependencies.md`). Numbers: Angular 690 tests in 37 files, 32 architecture tests, 6 build checks.
- M4 round 3 (narrow final check of `f551d75`; both reviewers CHANGES REQUIRED, no BLOCKER; the independent reviewer re-ran the author's mutations and added ten of its own, the security reviewer re-ran all ten of its round 2 reproductions in the production build and got clean results, then reproduced one new hole): **the epoch covered only requests that began before a session ended**. A status poll (every 2 s while a document is processing) or a chat question started AFTER sign-out, while the page still waited for a slow sign-out, carried no token, got a 401 and refreshed with the still-live cookie, which signed the client back in (reproduced: header back after 4 s, `/login` bounced by `guestGuard`, browser Back reopened the previous user's app). Fixed three ways: a request that carried no token is never refreshed for (HTTP interceptor and chat stream client; only start-up may begin a session from the cookie); the shell goes to the login page at once instead of after the server's answer; a second 401 on a replay ends the session only under the epoch the request began in. Also: the login redirect fires once per burst of failures, not once per waiting request; an uploaded document that somebody else deleted no longer stays as a Processing row that keeps the page polling (a poll asked after the upload finished is the authority); the vacuous `disposed` test now destroys only the page's injector; a permissions save whose list was edited during the re-read says so instead of vanishing; the login retry guard is tested through the method; the e2e password helper sets the value with `evaluate` (the HTML report titled a `fill` step with the password) and clears the field when a sign-in fails (the failure snapshot had kept it); the `check:dist` test title no longer claims to read nginx.conf; the nginx policy is pinned in full, an `add_header` inside a `location` or without `always` fails a test, and `setHTMLUnsafe`, `parseHTMLUnsafe` and `srcdoc` joined the text scan. **Found by reading nginx, not by a test: the upload rate limit matched every method on `/api/folders/<id>/documents`, so the 2-second status poll and the document list shared the 30-a-minute upload budget (a second tab or user behind one address would get 429s); the zones are keyed on POST only now (an empty key is not limited). Not run: no nginx here.** CI: the full-tree audit gains a blocking `--audit-level=critical` step beside the non-blocking high one. Verified after the fixes: every new test fails without its fix (15 mutations, all caught, including the `disposed` check and the retry guard that had survived, and the nginx weakenings the security reviewer found passing); the security reviewer's sign-out reproductions (poll after sign-out with a hung, slow and failing logout, a question typed after sign-out, a stale second 401, a hung logout) are clean against a fresh production build; the real-browser suite against the real API on LocalDB: **16 passed, 1 skipped** (the real-model test). Two e2e findings of mine: the sign-out test now waits for the server's 204 before reloading (the page leaves at once now, so an instant reload cancelled the request: ADR-013 point 8), and the local test timeout is 150 s (a 429's wait for the sign-in limit, up to 70 s, was longer than the old 60 s and failed a test that has nothing to do with rate limiting). Numbers: Angular 699 tests in 37 files (coverage 97.2% statements, 92.8% branches, 96.7% functions, 97.2% lines), 34 architecture tests, 6 build checks, initial bundle 320.89 kB; .NET 1,241 passed + 7 skipped (RabbitMQ needs a broker), build 0 warnings, format clean.
- M4 round 4 (narrow check of `1abcc83`; both reviewers CHANGES REQUIRED, no BLOCKER; both confirmed every round 3 fix, found no way for a signed-out client to get a token back, and re-ran the sign-out reproductions clean): **the nginx fix opened a hole**: keying the upload limits on POST only left every other method on that path (PUT, PATCH, DELETE, a GET that declares a body) with an empty key, so nginx buffered up to 22 MB per request for an unauthenticated client with no connection or rate cap, which is exactly what the limit is for. The key now counts everything **except a bodyless GET or HEAD** (`$request_method:$content_length$http_transfer_encoding` against `^(GET|HEAD):$`; the nginx documentation confirms `$content_length`, a variable map value and that an empty key is not accounted), and a test evaluates the rule on sample requests (PUT, DELETE, a GET with a length, a chunked GET, the status poll). **Found while checking the nginx documentation: the upload location's regex contains `{36}` and was not quoted; nginx says a regex containing `}` or `;` must be enclosed in quotes, so that line has most likely been invalid since M2 and the frontend container would not have started.** It is quoted now, and the nginx tests tokenise the file (a one-line `location { add_header ...; }` is found, an unquoted brace fails) and pin the header values. Also: a late failure no longer redirects over a sign-out whose login page is still loading (it left `/login?returnUrl=<previous user's page>`; reproduced by the security reviewer with the login chunk held back, clean now), and `redirectToLogin` cannot stay switched off after a failed or thrown navigation; sign-in waits for the sign-out request (the logout answer deletes the refresh cookie, and one arriving after the next person's sign-in would delete theirs; `signingOut`, at most 8 s, the form says so without claiming a sign-in); the e2e helper clears the password field after a successful sign-in too (a later failed assertion put it in the failure snapshot). Test gaps closed: the `redirecting` reset, the `saved() !== opened` clause, two uploads during one poll. Verified: 15 more mutations of the new tests, all caught; the browser reproductions clean in a fresh production build (including the stale-redirect probe: the final URL is plain `/login`); the real-browser suite against the real API: 16 passed, 1 skipped. Numbers: Angular 707 tests in 38 files (coverage 97.2% statements, 92.8% branches, 96.8% functions, 97.3% lines), 36 architecture tests, 6 build checks, initial bundle 321.24 kB; .NET unchanged (1,241 passed + 7 skipped). Not run: nginx, compose, the CI Playwright step.
- M4 round 5 (final check of `0cd38fe`; **both reviewers APPROVE**, nothing blocking). Open MINOR and NIT items are recorded under "M4, residual after round 5" in the known gaps, not fixed. M4 is merged into `main` locally (not pushed) with the numbers of round 4: Angular 707 tests in 38 files, 36 architecture tests, 16 e2e passed and 1 skipped against the real API on LocalDB, .NET unchanged (1,241 passed and 7 skipped); the Docker run above came after the review and changed no code.
- M0 round 1: reviewer found a **BLOCKER** (backend image could not build: the CA1716 suppression lived only in the
  repo-root `.editorconfig`, outside the Docker build context) plus an overclaimed Application-layer rule and gaps in the
  module and no-HTTP lint rules. Security reviewer: no BLOCKER; MAJORs on opt-in API-key checking, Qdrant exposure, flat
  networking, placeholder secrets, and `sa`/JWT defaults in compose. All fixed or carried into M1 above.
- M0 round 2: both reviewers **APPROVE** (no BLOCKER or MAJOR). Verified independently: the backend image build step now
  succeeds without the root `.editorconfig`, the API-key middleware survived about 45 raw-socket bypass probes against a
  real uvicorn process, and every round-1 item was FIXED or DEFERRED with a record. Their remaining MINOR/NIT items were
  then applied (listed in the commit message); that last small commit was verified by me but not re-reviewed.

- M1 round 1: reviewer **CHANGES REQUIRED** (2 BLOCKER, 1 MAJOR, several MINOR): the CI smoke test expected a 404 from an unknown route but
  default-deny answers 401 (CI would have failed deterministically); the start-up guard tests failed in about half of the full runs
  (a `WebApplicationFactory` race when a host fails fast; ADR-005 overclaimed the earlier lock); the refresh endpoint deleted the cookie
  on every failure, contradicting ADR-002; parallel logins broke the lock-out. Security reviewer: **CHANGES REQUIRED**, no
  authentication bypass, forgery, privilege escalation or folder-existence oracle found, but three MAJORs: parallel logins bypassed the
  5-try limit (36 of 40 requests returned 500, at least 80 guesses evaluated, audit rows lost), the locked-out/refresh behaviour let anyone
  keep an account (even the only Admin) signed out, and the per-address rate limit collapses to one bucket behind a TLS terminator
  (plus IPv6 /64 bypass). MINOR: account-enumeration timing (about 30 ms), `JsonStringEnumConverter` accepting `"Viewer, Manager"` (= Admin),
  unique-violation/deadlock races ending as 500, forgeable text in audit rows, anonymous audit growth, sliding refresh expiry with no cap,
  raw security stamp in the JWT, test gaps (no concurrency, log, forwarded-header, audit-rollback or route-enumeration test).
  **Fixed in round 2:** atomic attempt claiming before the password check; refresh allowed while locked, cookie cleared only for dead
  tokens, `Auth.RefreshConflict` 409 for the race loser; decoy work equalising timing (medians within a few milliseconds, about 4 ms residual); strict enum converter;
  one 409 handler for races plus retries in logout/revocation; masked email domain whitelist, no audit for unissued tokens, actor never
  guessed; absolute 30-day session cap (migration regenerated); stamp fingerprint in the JWT; nginx body caps, `$http_host`, `real_ip`
  guidance; IPv6 /64 rate-limit keys; start-up tests moved to validators and a generic host (and the 4060 branch fixed); route-enumeration
  test; seeder, forwarded-header, log-capture, audit-atomicity and concurrency tests; vacuous compose check fixed; gitleaks config; pip-audit
  pinned. Recorded, not fixed (with reasons above): stale-grant revival, no password reset/deactivate (M4), `db_owner` runtime login,
  cosmetic 415/Location, SHA-pinned Actions.
- M1 round 2: security reviewer **APPROVE** (all three round-1 MAJORs fixed or honestly recorded; probes re-run against the new code:
  40 parallel wrong logins gave 40x 401 and no 500, at most five guesses evaluated, locked-out refresh 200, logout-vs-refresh 25/25 clean,
  timing gap about 4 ms, enum bypass closed, session cap verified at the boundary). Independent reviewer **CHANGES REQUIRED** on one MAJOR in
  my round-1 fix: claiming one of five attempt slots *before* checking the password let overlapping correct logins (6 of 6 rounds with two
  parallel logins after four typos; 35 of 40 in a burst) and cancelled requests (29 of 48 trials left the count at 5 with no lock) lock the
  real owner. Both reviewers' other findings (duplicate-key race logging the clear email through EF Core's Error-level event, the dead
  documentation claims about the per-address limit, a stale browse-localhost caution, the migration replacement, plan A9 wording) are
  addressed below.
  **Fixed for round 3:** the claim-first design was replaced (it could not be patched safely): password checks for one account now take
  turns (`LoginAttemptGate`), a failure is one atomic `UPDATE` that becomes the lock-out at five, nothing is reserved in advance. Tests
  that fail against the old design: parallel correct logins, the double-click-after-typos scenario, aborted correct login, aborted wrong
  guess state, lock-out-disabled users; plus gate unit tests and a log check for the duplicate-key race (EF Core's `Update` and
  `Database.Command` error events are silenced because they print the clear key value; the conflict handler logs the SQL error number).
- M1 round 3: independent reviewer **APPROVE** (MINOR only: the audit saves in the login handler used the request's cancellation token, plan A1
  overclaimed for huge bursts, a gate timeout had no audit reason of its own, ADR timing numbers slightly optimistic, break-glass SQL needs
  `QUOTED_IDENTIFIER ON`). Security reviewer **CHANGES REQUIRED** on one MAJOR in my round-2 design: the password hash ran *inside* the
  per-account gate, so two simultaneous wrong guesses against a real account took about 155-170 ms against about 82-88 ms for the same pair
  against an unknown or a locked account (an existence and lock-state oracle that also costs the pair two of the five attempts). MINOR: the
  ADR's "refused at once" was false under a flood (queued attempts delayed the account by up to the 10 s wait).
  **Fixed for round 4:** the hash now runs outside the gate; the attempt then takes a turn that is only a few milliseconds of SQL, re-reads the
  lock, and acts on the result only if the account is still open (a result that arrives after the lock is discarded, even a correct one); a
  locked account is refused before queueing (cheap pre-check, dummy hash burned); a gate timeout is audited as `too_many_queued_attempts` with
  the same generic 401; the audit saves ignore the cancellation token; ADR-002 (flood wording, history, break-glass `sqlcmd -I`) and plan A1
  reworded. New tests that fail against the round-2 design: simultaneous-pair latency for real/unknown/locked accounts (168 ms against 88 ms
  before), a locked account refused while another attempt holds the turn (waited the full 5 s before), plus a login that must wait for its turn,
  the Busy audit reason and the audit saves with a cancelled token.
- M1 round 4: security reviewer **APPROVE** (no BLOCKER or MAJOR; re-ran its own probes against the real server: simultaneous pairs 85 / 78 / 75 ms
  for real / unknown / locked against 154 / 80 / 78 ms for the previous commit; 40 to 200 parallel guesses gave no 500s, exactly 5 failures
  counted and a consistent audit; owner never locked by parallel or aborted correct logins; forced gate timeout gave the same 401 and counted
  nothing; 95 regression checks across JWT, refresh, cookies, RBAC, default-deny, rate limits, headers and logging passed). Independent reviewer
  **CHANGES REQUIRED** on one MAJOR: the "waited too long for a turn" branch had no test against the real code (a mutation that let a
  timed-out attempt act anyway left all 61 related tests green). MINOR: no deterministic test for "a result that arrives after the lock is
  discarded" and a burst assertion looser than the behaviour; the timing test could fail on a loaded machine; docs overclaimed ("cannot be
  told apart", "same kinds of reads"); aborted requests logged an unhandled `SqlException` and a 500; a password upgrade could write a stale
  user row; the audit page sorted the whole table (25 s at 11,500 rows, found by the security reviewer); stale comment, missing detach and
  duplicated UPDATE lambdas.
  **Fixed for round 5:** `Auth:LoginQueueWait` setting (default 10 s) and an integration test that holds the turn (refused, audited as
  `too_many_queued_attempts`, counter untouched, nothing issued, owner can still sign in); deterministic test that a correct password
  arriving after the lock is discarded (gate waiter count, lock set in the database, counter not reset) and the burst test now asserts exactly
  4 `bad_credentials` / the rest `locked_out`; timing test compares the spread of the three medians against max(35%, 40 ms) with one retry
  and runs alone; ADR-002 and the code summary now say the paths differ (3 / 5 / 6 statements) with a measured ~10 ms accepted residual and
  what the test does and does not catch; `ClientAbortedExceptionHandler` (499, Debug log, only when the request was aborted); password
  verified with `IPasswordHasher` and an upgrade written as a one-column update inside the turn (tests: upgrade works and keeps sessions,
  a wrong password never upgrades, an upgrade racing a lock-out never erases the lock); audit ordering is newest first then Id descending so the
  time index serves it (4 ms against 25 s at 11,500 rows, measured by the security reviewer; a paging test with equal timestamps);
  one shared UPDATE for the failure count and the decoy; the unknown-role path detaches its user.
- M1 round 5: security reviewer **APPROVE** (no BLOCKER or MAJOR; real-server probes: pair timing 79.7 / 72.5 / 73.1 ms for real / unknown / locked, 40 to 200
  parallel guesses gave exactly 5 answered and no 5xx, hash upgrade changes only the hash column and survives a lock race 25/25, all-or-nothing state across
  aborted login, refresh, logout, create-user and role change, regression pass clean). Independent reviewer **CHANGES REQUIRED** on one MAJOR: the new abort handler matched only
  the outermost exception type, so a cancelled `SaveChangesAsync` (EF Core wraps the SqlException in a `DbUpdateException`) and a cancelled query wrapped in an
  `InvalidOperationException` were still an Error log and a 500, on anonymous refresh and logout among others (reproduced with a real blocked save).
  Both reviewers also raised: any `DbException` after an abort was demoted to Debug (real faults could hide) and the exception, with a possible clear key value, was
  logged; the upgrade hash was computed before the turn, so a discarded correct guess against a stale hash finished last (a latency signal); the dummy hash was fixed at the
  default cost (an operator raising the iteration count would reopen the existence oracle); the 100 ms floor of `Auth:LoginQueueWait` let a flood refuse honest queued logins;
  a stale `UserManager` write in a role change could still erase a lock; the timing guard fails under CPU saturation and the 10 ms figure is an idle-machine number; a
  test named after the stale-row scenario did not test it; several doc overclaims.
  **Fixed for round 6:** `DbCancellation` looks through the wrappers and accepts only cancellations (`OperationCanceledException` or a SqlException with error number 0),
  the handler logs no exception content, and a test cancels a real save blocked on a table lock in SQL Server (plus unit cases: wrapped cancellation handled, wrapped fault
  and plain bug not); the upgrade hash is computed after the turn and only for an attempt that was acted on (counting hasher: exactly one hash for a success, none for a
  discarded attempt); `DummyPasswordHash` is made by the registered hasher (test with a non-default iteration count); queue wait floor 1 s; every counter, lock and hash write
  replaces the concurrency stamp and a role change that loses the race answers 409 (test: a stale copy can no longer erase a lock); a hasher hook sets the lock DURING the hash
  (the real stale-row test); a real SQL Server ordering test with equal timestamps; docs say the 10 ms is an idle figure and record the contended-load gap; `Auth:LoginQueueWait`
  in `appsettings.json` and the README.
- M1 round 6: security reviewer **CHANGES REQUIRED** (no BLOCKER; re-probed on real Kestrel and SQL Server: guess budget exactly 5 answered under 40 to 200 parallel guesses, a
  discarded correct guess against a stale hash no longer visible by latency (+46 ms before, 0 now), upgrade writes only the hash and the concurrency stamp, the stamp bump adds no
  denial of service, state all-or-nothing under thousands of aborts, 62 regression checks pass) with one MAJOR: aborts still ended as Error logs or 500s in three ways: the
  JwtBearer handler logged a cancelled session check at Error (about 16% of aborted authenticated reads, about 40 Error lines per second from one signed-in user), EF Core's
  transaction category logged "An error occurred using a transaction" (aborted admin transactions), and `DbCancellation` missed two shapes (a server-raised error 3980 and a bare
  `InvalidOperationException("Operation cancelled by user.")`, 49 aborted requests ended as 500). MINOR: after a hash-cost increase an account not yet upgraded verifies faster than
  the new-cost dummy; the first unknown-email request paid for the dummy. Independent reviewer **CHANGES REQUIRED** with no production bug and one MAJOR: the tests for "a real database
  fault stays an error" used a fake exception, so the `SqlException` branch had no negative test (mutating it to "any SqlException" kept all tests green); MINOR: the 409 mapping of
  a lost role-change race and the stamp on the success reset and the upgrade were untested, "one column" wording, "server errors are positive" claim false, plan A1 and the summary
  overclaims, README, timing guard on the edge.
  **Fixed for round 7:** the session check ignores the client's cancellation; the EF transaction category is silenced like `Update` and `Command`; `DbCancellation` accepts exactly the
  observed cancellation shapes (client-side number 0 below class 20, server error 3980, the bare InvalidOperationException) and rejects deadlocks, timeouts, kills, outages and lone severe
  errors (unit tests build real `SqlException` objects, plus real SQL Server tests: a blocked save, a blocked transaction and a blocked authenticated read are cancelled quietly, a real
  lock timeout 1222 coinciding with an abort stays a 500 with an Error); a role change that really loses a race (an EF interceptor changes the stamp inside the transaction) answers 409
  and audits nothing; a stale-write test per write (failure count, success reset, upgrade); the dummy hash is made when the host starts and a failure is not cached; the docs name the idle
  versus contended timing, the hash-cost window, the abort shapes and the per-process scope.
- M1 round 7: security reviewer **APPROVE** (no BLOCKER or MAJOR; about 50,000 aborted requests against HEAD gave 0 Error events and 0 5xx where the previous commit gave 78 to 171
  Error lines and 0.6 to 1.4 5xx per 1,000; state all-or-nothing in every abort run; silencing the EF transaction category hid nothing (every connection loss, begin, save and commit
  failure still surfaced as a logged exception or a 409 Warning); a failing hasher stops the host in under a second and a slow one only delays start; 63 of 64 regression checks pass, the
  one failure a false positive on the masked-email domain; guess budget, correct-login bursts, JWT forgery, refresh rotation, cookies, RBAC, rate limits and PII scan clean).
  MINOR-1: the session check I had made uncancellable pins pooled connections when a user's row is locked (measured: 201 of 300 other-user requests 500, 1,005 Error lines; the
  cancellable check left them at a 7 ms median). MINOR-2: aborted heavy admin list reads sometimes ran about 25 s on LocalDB (memory-grant waits that ignore the cancel). NITs: broader
  `DbCancellation` than needed, the ADR deadlock claim, EF-created databases have read-committed snapshot (RCSI) on, the host-start test checked less than its name. Independent reviewer
  **CHANGES REQUIRED**, no production bug, one MAJOR: the warm-up tests could not fail (a no-op `StartAsync` kept all tests green). MINOR: the 1222 test only asserted "500 plus some
  Error", the `DummyPasswordHash` summary still implied an operator setting, the bold ADR sentence lacked "per API process", three different idle timing figures, the "on the edge"
  wording, A1's duplicated clause, the `DbCancellation` soft spots undocumented.
  **Fixed for round 8:** the session check is cancellable again and the cancellation is caught inside the bearer event (a test locks one user's row, abandons 15 requests against a pool of
  6 and requires another user's request to succeed within 3 s, with no Error events); the warm-up tests assert the hash was made by the warm-up itself and that the first
  unknown-email login after start-up makes none of its own (own class and host); the 1222 test asserts SQL Server error 1222 in the logged chain and that the client had already gone;
  the bare-exception shape is matched on its whole message; the warm-up class has its own file; one timing figure (about 10 to 16 ms idle); ADR-002 states "per API process", the
  deadlock Error line, the soft spots and the admin heavy-read stall; ADR-005 notes the snapshot-isolation difference.
  Two findings from my own mutation checks while fixing this: (1) with the catch in the bearer event disabled, the dedicated abort test still passed about 60% of the time
  when run alongside another test: SqlClient reports a cancelled command either as an `OperationCanceledException` or as a `SqlException` depending on a race inside the library, and
  only the `SqlException` is logged at Error by JwtBearer. The test now repeats the abort 12 times (16 of 16 detections, alone and alongside the pool test; SUPERSEDED: round 8 could not reproduce this in the full suite, see round 8), and the pool test also
  asserts that no Error was logged. (2) The real-fault test could not assert the exception handler's own Error line (an unexplained gap at the time; SUPERSEDED, the cause was found in round 8), so it asserts what is deterministic:
  the probe saw a real `SqlException[1222]` after the client had gone, the pipeline answered 500 (a quiet 499 fails it, mutation-checked) and an Error-level event was recorded.
- M1 round 8 (final narrow check of `11321d9`; both reviewers were resumed after an API usage-limit interruption): security reviewer **APPROVE** (no BLOCKER or MAJOR). Real Kestrel
  host on LocalDB, `2b18bc9` against `11321d9`: with a held row lock and 300 abandoned reads the pool drained on `2b18bc9` (277 5xx, 1,328 Error lines, 15 s pool timeouts) and other users were
  untouched on `11321d9` in 7 of 7 runs (300 of 300 OK, 0 Error events, 0 5xx; every abandoned request ended as a quiet 401); about 17,000 authenticated requests with random aborts gave
  0 Error events and 0 5xx; real faults stayed loud (500 for a missing table, a killed session and an offline database, 409 for a deadlock) and an aborted request never ran its endpoint;
  abort handling on login, refresh, logout, user creation, folders and role change gave 0 Error events with consistent state; 40, 100 and 200 parallel wrong guesses always gave exactly four
  bad-credential answers plus the one that starts the lock-out. MINOR-1: no test pinned the catch in the bearer event (a catch that swallows everything, or one that marks the request signed in,
  passed all 314 tests). MINOR-2: a sustained flood still drains the pool (known gap above). NITs: the ADR should say the row-lock case needs read-committed snapshot off; one unreproduced
  lag; 4% to 6% of aborted authenticated reads are logged as 401 (documented). Independent reviewer **CHANGES REQUIRED**, no production bug; the round-7 fixes were verified by mutation (warm-up
  no-op: 2 of 4 filtered tests red; any `SqlException` as a cancellation: the 1222 test and 8 `DbCancellation` cases red; message matched by `Contains`: 1 red). One MAJOR: the tests that guard the
  bearer catch could pass with the catch removed (it removed: the pool test failed 6 of 8 runs, the abort test 2 of 8, and the full suite passed 314 of 314 in 3 of 4 runs). Cause, which also
  explains the earlier "unexplained" missing log line and supersedes my statements above that it was "not the static logger" and "16 of 16": `UseSerilog` was called without
  `preserveStaticLogger`, so each test host assigned its logger to Serilog's process-wide static logger and closed it on dispose; loggers the framework created meanwhile (JwtBearer's per
  request, the exception-handler middleware's at start-up) wrote to a logger without that host's sinks (the handler line was missing in 2 of 4 full runs, present in 8 of 8 with
  `preserveStaticLogger: true`; with the catch removed both tests then failed in 4 of 4 full runs). A real process has one host, so production was never affected. MINORs: an unbounded
  `await` (a regression hung a test for 6 minutes), dead `ChainOf`, `LastFault` not reset, the guess budget worded two ways ("five per instance" against "exceed five by at most the number of
  instances"). NITs: "snapshot isolation" against read-committed snapshot, "about 10 ms". The machine's .NET 10 SDK had meanwhile disappeared (only SDK 11 left, so `global.json` could not be
  resolved); SDK 10.0.404 was installed side by side with winget on the user's instruction.
  **Fixed for round 9:** `preserveStaticLogger: true` in `Program.cs`; `LogIsolationTests` (a second host is started and disposed, then JwtBearer's Error line must still reach this host's log;
  fails 2 of 2 with the setting reverted); the 1222 test asserts the exception handler's own line again; `SessionCheckFaultTests` (a session check the test controls: a database fault before
  or after the client has gone, and a cancellation that did not come from the client, must each be a 500 with an Error, plus a valid-and-ended-session control; a catch that swallows everything
  turns 4 red (3 of the 4 `SessionCheckFaultTests` and `LogIsolationTests`), a catch that no longer requires an abort turns 1 red); the abort test requires every aborted request to end as 401 (a catch that marks it signed in turns it red, 2 of 2);
  with the catch removed the abort test and the pool test failed 3 of 3 runs; the waits in the abort tests are bounded (10 s and 5 s); dead `ChainOf` removed and `LastFault` reset; the guess
  budget is worded once everywhere ("can exceed five by at most the number of instances": ADR-002, `M1.md`, `UserAccountService`); ADR-005 says read-committed snapshot (RCSI) and records the
  logger setting; ADR-002 says the row-lock case needs RCSI off and documents the sustained-flood limit and the two new test groups; the "unexplained" gap is removed and the sustained-flood
  gap added. Tests: .NET 599 = Domain 97 + Architecture 15 + Application 168 + Integration 319 (was 594); the integration suite passed 319 of 319 in five consecutive full runs; build 0 warnings;
  `dotnet format` clean. Not re-verified here: anything on a TCP SQL Server or Docker. Leftover from the round-8 reviews: 6 orphan `DocuMindTest_*` LocalDB databases (not dropped).
- M1 round 9 (final narrow check of `d8a5636`): independent reviewer **APPROVE** and security reviewer **APPROVE**, no BLOCKER, MAJOR or MINOR from either. Independent: clean `git archive` copy,
  the repo's own SDK pin (10.0.404), build 0 warnings, `dotnet format` clean, 97 + 15 + 168 + 319 = 599 tests, the integration suite green in 6 of 6 full runs (3 idle, 3 under load); ten
  mutations of its own, each against the FULL suite, all caught (`preserveStaticLogger: false` 3 of 3, `LogIsolationTests` and the 1222 test red; catch removed 3 of 3, abort and pool tests
  red; catch swallows everything 4 red; catch marks the request signed in, abort test red; catch without the `RequestAborted` condition 1 red; any `SqlException` as a cancellation 10 red;
  uncancellable check 3 red; catch matching only `OperationCanceledException`, catch matching any exception, validator ignoring the token: each red); the new and changed classes ran 10
  times alone and 12 times alongside a full suite, all green; no leaked databases or locks; the Serilog.Extensions.Hosting 10.0.0 source confirms the cause (with `preserveStaticLogger:
  false` the logger is assigned to the static one, the factory takes whatever is static when a framework logger is created, and disposal calls `Log.CloseAndFlush`). Security: the
  production delta is `Program.cs` plus one comment and nothing test-only is in the published assemblies; real Kestrel hosts of `11321d9` and `d8a5636` wrote identical console output (24
  JSON lines, 13 of 13 request lines with a CorrelationId, appsettings overrides still applied), forced faults (missing table, database offline) gave the same 500s and the same Error lines
  on both, a secret and PII scan found 0 leaks; nine catch mutants all go red (swallow-everything and signed-in also against the whole suite: 315 and 318 of 319); 40, 100 and 200
  parallel wrong guesses gave exactly four bad-credential answers plus the lock-starter, no 5xx. Doc NITs fixed after approval (no code changed): "3 of 4" now "4 red", the RCSI
  wording here and the "row-lock form" qualification in ADR-002. Code NITs are listed under known gaps. Not verified: a TCP SQL Server, Docker, nginx, real browser aborts, a
  non-English SqlClient culture, graceful-shutdown flush, the `Database.Transaction: Fatal` override on a transaction-level fault, the sustained-flood numbers (not re-run).
  Final numbers: build 0 warnings, `dotnet format` clean, .NET 599 (Domain 97, Architecture 15, Application 168, Integration 319), line coverage Domain 90.8% and Application 97.0%.

- M2 round 1 (`8ff0ed2`): independent reviewer **CHANGES REQUIRED** (3 MAJOR) and security reviewer **CHANGES REQUIRED** (3 MAJOR); neither found an access-control bypass, an IDOR, a folder-existence
  oracle or a secret in git (both ran their own builds and mutation or probe campaigns; dependency audits clean). MAJOR: (1) the worker CPU denial of service: a 3 KB PDF kept pypdf busy for
  minutes, 30 pages sharing one stream for 5 minutes (the character cap is only checked after a page), and the worker takes one message at a time; (2) aio-pika drops a returned message
  silently unless the channel has `on_return_raises=True`, so the integration test would have failed on the first CI run and ADR-007's "fails loudly" was false for the worker; (3) a user's
  delete or reprocess racing the dispatcher got a spurious 409 (the dispatcher bumps the `rowversion`), reproduced on a clean checkout, and `A_delete_is_published_after_its_upload_in_that_order`
  failed about 1 run in 3; (4) the worker held the Gemini key and the internal API key; (5) the one shared, administrator broker login (design limit, recorded). MINOR: malformed multipart bodies
  gave 500, uploads in flight unbounded, Unicode tag characters (ASCII smuggling) survived in names and chunk text, a trailing slash in the storage root silently orphaned files, the dispatcher
  was silent, payload indexes only created with the collection, a stale collection cache after a failed write, file names kept in the outbox for ever, digit-heavy text under-estimated,
  directory modes ignored the umask, the worker was killed after 10 s of a 30 s grace.
  **Fixed in round 2:** PDF parsing in a killable child process (60 s, 2 GiB on Linux, no secrets in its environment, only known error codes accepted); `on_return_raises=True`; Delete and Reprocess start
  again after losing a race and the dispatcher records a lost race without republishing; `WorkerSettings` and `worker.env.example` (no Gemini or internal key), no `env_file` for the worker, read-only
  `models` volume for the ai-service, `stop_grace_period` 40 s, 7 more compose invariants (43; 11 compose mutations caught); guarded form read (400, 408, 413), 3 uploads per user and 16 in all, nginx
  `limit_conn`/`limit_req`/body timeout (not run); tag characters stripped by code point in names, decoded, scanned, flagged (`hidden_text`) and removed from stored text; storage root normalised and
  directory modes set after `mkdir`; dispatcher failures logged (type only); payload indexes ensured on every start and the collection cache reset after a failed write; processed outbox rows purged after 7
  days; digits and punctuation cost 2 per token. ADR-007 and ADR-008 amended (including the things accepted: shared broker identity, single-dispatcher ordering, short delete retry, status events
  dead-lettered when the retry cannot be republished). **Numbers after the fixes:** .NET 894 passed + 7 skipped (Domain 187, Architecture 15, Application 291, Integration 401; the 7 are the broker tests);
  Python 289 passed + 1 skipped + 7 integration deselected, coverage 97.43%; ruff, mypy and `dotnet format` clean, build 0 warnings; 19 new .NET and 19 new Python mutations, all caught (two of the new
  tests were first vacuous, one `ShouldAllBe` on an empty list and one limiter test too lax; both fixed after the mutation survived). Still NOT run here: anything with a real broker, Qdrant server, nginx,
  the e5 model, an image build or a Linux kernel (memory cap, file modes, symlinks).
- M2 round 2 (`bc8b897`): security reviewer **APPROVE** (no BLOCKER or MAJOR; re-verified F1, F3 to F6, F8, F9 live; agrees that the shared broker identity is a design limit accepted for M7; MINORs: a writer can
  still occupy the worker up to 60 s per upload, the global upload cap can be used up by six write-capable accounts talking to the API directly; NITs: other invisible characters, the child is not a security
  boundary, three compose mutations passed). Independent reviewer **CHANGES REQUIRED**: all round-1 findings verified fixed (including 15 of 15 dispatcher test runs solo and under CPU load, live
  413/400 for hostile bodies, no permit leak after 55 aborted or malformed uploads, 43/43 compose invariants on raw and rendered files), but ONE NEW MAJOR introduced by the sandbox: the child wrote text to a
  platform-encoded stdout (cp1252 on Windows cannot carry Hindi) and no UTF-8 can carry a lone surrogate, which pypdf yields from broken font maps, so such documents failed permanently as `Pdf.Unreadable`
  where round 1 had ingested them; no test sent non-ASCII text through the child. MINOR: the new token estimate still let numeric tables (up to 557) and URLs (660) exceed e5's 512 tokens, and the
  docstring said they stayed under it.
  **Fixed for round 3:** the child writes ASCII-escaped JSON as bytes, lone surrogates become U+FFFD where pypdf text is extracted and again where it is read back (`core/text.py`), three tests send Hindi,
  astral text and a lone surrogate through a real child without `-X utf8`; the estimate is now 1 token per ASCII digit or punctuation mark and 2 characters per token for other non-ASCII text, measured
  with the real e5 tokenizer (maximum 411 real tokens over five text types, none over 512; before 569 and 637); `check-compose.py` gained invariants for the worker's mounts, the Docker socket, `user: root` and
  a `guest` broker login (47 invariants; 16 of 16 compose mutations caught); ADR-007 and ADR-008 say plainly that the worker holds the shared login and that the child is a resource limit, not a boundary; nginx
  comment on address-keyed limits. Python: 299 passed + 1 skipped, coverage 97.45%; 5 new Python mutations caught. One slip of mine in this round: an append script truncated an existing test file when it failed
  halfway; restored from git and the new tests moved to their own files.
- M2 round 3 (`9bd11e7`, narrow check of the fixes for the round-2 MAJOR and MINOR): independent reviewer **APPROVE** and security reviewer **APPROVE**, no BLOCKER or MAJOR. Independent: real PDFs with a
  ToUnicode map (Hindi, astral, lone high and low surrogates, adjacent lone halves, CJK) through the real `SandboxedExtractor` without `-X utf8` on Windows, 5 M Devanagari characters in 4 s; 18 hostile
  samples chunked with the real code and counted with the real e5 tokenizer (largest 485 for the sample types the estimate is built for; see the known gap for what it does not cover); 13 compose
  mutations of its own caught; all its earlier mutations caught against the changed code. Security: hostile children against the real parent (no injection, forged code or memory problem; 160 MB peak for
  5 M astral characters), the three compose mutations it had found are caught. Doc-only follow-up after approval: the `tokens.py` docstring now says what was and was not measured (no logic changed).
  **M2 merged into `main` after this round.** Review summary: 3 rounds; round 1 both CHANGES REQUIRED (3 MAJOR each), round 2 security APPROVE and independent CHANGES REQUIRED (1 new MAJOR, caused by the
  round-1 sandbox), round 3 both APPROVE. Final numbers on `9bd11e7` plus the docstring: .NET 894 passed + 7 skipped (Domain 187, Architecture 15, Application 291, Integration 401; the 7 are the broker
  tests); Python 299 passed + 1 skipped + 7 integration deselected, coverage 97.45%; ruff, mypy, `dotnet format` clean, build 0 warnings; compose 47/47. The first CI run is the real verification of everything
  that needs Docker, a broker, a Qdrant server, nginx, the e5 model or a Linux kernel.

- M3 round 1 (both reviewers CHANGES REQUIRED): security **BLOCKER**, the output filter let a citation-labelled link reference definition through when it was not at the start of a line (`> [1]: //host/x`
  then `![1]` renders a remote image, an exfiltration channel); fixed and covered by 18 exploit shapes, a `]:` forbidden pattern and a CommonMark oracle test (21 cases fail without the fix). Two MAJOR: the AI
  service could be silent about 223 s before its first event while the .NET idle limit was 2 minutes (rewrite is now one quick attempt, the worst case is computed and tested, the .NET default is 4 minutes), and the
  AI service loaded the e5 model at start-up although only the worker downloads it (restart loop on a fresh `up`; now lazy with a background warm-up). Many MINORs (see `docs/plan/M3.md`). Fixed in `1c43709`.
- M3 round 2 (`1c43709`): independent reviewer found no code defect (CHANGES REQUIRED for this file only: M3 was not recorded here); security reviewer found one MAJOR, **a citation that lost its target joined
  the next parenthesis into a link** (`[1](a)(//host/x)` became `[1](//host/x)`); fixed with a space after such a citation, tested with the reviewer's strings, a dense bracket/paren fuzz (4,000 cases) and the
  oracle (13 tests fail without the fix). Also: Ollama-alone rewrite timeout, start-up warning for silences above the relay limit, `rewrite_discarded` flag for a runaway rewrite, a bare address is read up to
  2,048 characters, only Ready documents can be cited, M4 href rule. Numbers after round 2: .NET 1,229 passed + 7 skipped (Domain 206, Architecture 29, Application 459, Integration 535; 1,232 after the round-3 fix below); Python 981 passed + 1
  skipped, coverage 98.8%; ruff, mypy, `dotnet format` clean, build 0 warnings.
- M3 round 3 (`8f3508f`, narrow check): independent reviewer **APPROVE** (re-ran both suites; its own 180,000-case bracket/paren fuzz found nothing), security reviewer **APPROVE** (about 250,000 more fuzz cases over three alphabets, the 2,048-character bare-address boundary at every split, nothing weakened). One MINOR from the security reviewer, fixed before the merge: with a Ready-only catalog a not-ready document in a folder the caller cannot read would have been audited as `citation_document_missing` instead of `permission_leak_blocked`; the catalog now returns every document's folder and a separate list of the not-ready ones, and an unreadable folder wins whatever the status (3 new .NET tests; no further review round, the change is the reviewer's own suggestion). **M3 merged into `main`.** Review summary: 3 rounds; round 1 both CHANGES REQUIRED (1 BLOCKER, 2 MAJOR), round 2 independent CHANGES REQUIRED (docs only) and security CHANGES REQUIRED (1 MAJOR), round 3 both APPROVE. Final numbers: .NET 1,232 passed + 7 skipped (Domain 206, Architecture 29, Application 462, Integration 535); Python 981 passed + 1 skipped, coverage 98.8%; ruff, mypy, `dotnet format` clean, build 0 warnings. The controller refactor (ADR-009) is on the same branch and was reviewed with M3.
