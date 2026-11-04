# Progress

Workflow per milestone: plan → tests first → build → verify → review → fix → record → report (spec 9.2).
Wait for "go" before starting the next milestone.

## Milestones

| # | Milestone | Status | Notes |
|---|---|---|---|
| M0 | Foundation | **done**, merged to main | `docs/plan/M0.md`; 2 review rounds, both reviewers APPROVE |
| M1 | Identity and RBAC | **in review** (branch `m1-identity-rbac`) | `docs/plan/M1.md`, ADR-002..006 |
| M2 | Documents and ingestion | todo | needs Docker Desktop on the dev machine |
| M3 | Ask with RAG | todo | |
| M4 | Angular app | todo | |
| M5 | Smart features | todo | |
| M6 | Tools and model routing | todo | |
| M7 | Evaluation and release | todo | |

## The 20 components

| # | Component | Milestone(s) | Done |
|---|---|---|---|
| 1 | System prompting | M3 | [ ] |
| 2 | RAG | M2 (ingestion), M3 | [ ] |
| 3 | RBAC | M1 | [x] |
| 4 | User context | M5 | [ ] |
| 5 | Memory management | M5 | [ ] |
| 6 | Conversation history | M3, M5 | [ ] |
| 7 | Prompt templates | M3 | [ ] |
| 8 | Guardrails | M3 (basic), M5 (full) | [ ] |
| 9 | Tool / function calling | M6 | [ ] |
| 10 | Intent classification | M5 | [ ] |
| 11 | Context management | M3 (basic), M5 (full) | [ ] |
| 12 | Response formatting | M4 (rendering), M5 | [ ] |
| 13 | Authentication | M1 (API), M4 (UI) | API [x] · UI [ ] |
| 14 | Authorization | M1 (API), M4 (UI) | API [x] (the internal key and context token for tools are M6) · UI [ ] |
| 15 | PII protection | M5 | [ ] |
| 16 | Prompt injection protection | M2 (ingestion scan), M3 | [ ] |
| 17 | Fallback handling | M3 | [ ] |
| 18 | Model routing | M6 | [ ] |
| 19 | Audit logging | M1 (auth events), M3, M6 | auth + permission events [x] · chat/tool events, retention [ ] |
| 20 | LLM evaluation | M7 | [ ] |

M0 was scaffolding only. M1 delivers component 3 and the API halves of 13 and 14, plus the auth and permission part of 19.

## Decisions and deviations

- ADR-001: modular monolith plus a separate Python AI service (`docs/adr/001-...`).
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
  nginx on 8080; every host port binds to 127.0.0.1. `scripts/check-compose.py` asserts all of this (23 invariants) and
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

## M0 security carry-over: what M1 did with each item

| Item | Status |
|---|---|
| Least-privilege SQL login (not `sa`) | **Done**: `sqlserver-init` + `docker/sqlserver/init.sql` (verified on a real SQL Server engine: `db_owner` of DocuMind only, not sysadmin, idempotent); `check-compose.py` enforces it. The compose stack itself is unrun (no Docker). |
| Trust the SQL Server certificate explicitly instead of `TrustServerCertificate=True` | **Deferred to M2**: needs a running container to produce and mount a certificate. Today: `Encrypt=True;TrustServerCertificate=True` on the isolated `data` network (api + init job only). |
| JWT key and seed-password guards, `${VAR:?}` in compose | **Done**: the API refuses to start on a missing, short (< 32 bytes), placeholder or low-entropy key; compose refuses to start without any new secret; seeding rejects policy-breaking passwords without printing them. |
| `ForwardedHeaders` trusting only the Docker network, restricted `AllowedHosts` | **Done**: forwarded headers trusted only from the frontend's fixed address (`/32`, pinned `edge` subnet); `AllowedHosts` lists named hosts. |
| Security headers on the API, `no-store` on auth responses, Permissions-Policy | **Done** (all `/api` responses are `no-store`). |
| TLS termination ADR | **Done**: ADR-004. |
| Per-route request size limits | **Done for the API**: 64 KB default for `/api`, overridable per endpoint through request-size metadata (the M2 upload uses it). nginx still allows 21 MB for `/api/`. |
| Python log masking filter | **Deferred to M3** as the item itself says ("before M3"): no Python code logs secrets today. |
| gitleaks, `npm audit`, `pip-audit` in CI (+ `dotnet list package --vulnerable`) | **Done** (CI only; `npm audit` and `pip-audit` were run locally and pass at the configured thresholds; gitleaks could not be run locally). 19 *moderate* npm advisories remain in dev tooling (typescript-eslint chain); the CI gate is `high`. |
| M2: `qdrant_api_key` in `Settings`, split worker settings, `files-data` ownership | Unchanged, still M2. |

## Known gaps / follow-ups

- **M1, expired refresh-token rows are never purged** (they only accumulate). Add a periodic cleanup when a background-job host exists (M2).
- **M1, no refresh grace window:** two tabs refreshing at once look like token reuse and sign the user out (ADR-002). The Angular client (M4) must refresh through a single flight.
- **M1, one query per authenticated request** for the security-stamp check; revisit with caching if M3 streaming makes it hot.
- **M1, audit retention setting** (component 19) is not built yet; it arrives with the rest of audit in M3. Authorization denials (403) are not audited, only logged.
- **M1, OpenAPI/Scalar** are not added yet (the Angular client generator needs them in M4).
- **M1, unverified here (no Docker):** the `sqlserver-init` service, the pinned `edge` subnet, the compose `depends_on: service_completed_successfully`, Testcontainers, the gitleaks image and the new CI smoke test. The SQL script and every shell step were run or syntax-checked locally; CI is the first real run.

- **Docker Desktop is not installed.** `docker-compose.yml` and the four Dockerfiles have never been run here. The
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

## Review log

- M0 round 1: reviewer found a **BLOCKER** (backend image could not build: the CA1716 suppression lived only in the
  repo-root `.editorconfig`, outside the Docker build context) plus an overclaimed Application-layer rule and gaps in the
  module and no-HTTP lint rules. Security reviewer: no BLOCKER; MAJORs on opt-in API-key checking, Qdrant exposure, flat
  networking, placeholder secrets, and `sa`/JWT defaults in compose. All fixed or carried into M1 above.
- M0 round 2: both reviewers **APPROVE** (no BLOCKER or MAJOR). Verified independently: the backend image build step now
  succeeds without the root `.editorconfig`, the API-key middleware survived about 45 raw-socket bypass probes against a
  real uvicorn process, and every round-1 item was FIXED or DEFERRED with a record. Their remaining MINOR/NIT items were
  then applied (listed in the commit message); that last small commit was verified by me but not re-reviewed.
