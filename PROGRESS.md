# Progress

Workflow per milestone: plan → tests first → build → verify → review → fix → record → report (spec 9.2).
Wait for "go" before starting the next milestone.

## Milestones

| # | Milestone | Status | Notes |
|---|---|---|---|
| M0 | Foundation | **done**, merged to main | `docs/plan/M0.md`; 2 review rounds, both reviewers APPROVE |
| M1 | Identity and RBAC | todo | |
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
| 3 | RBAC | M1 | [ ] |
| 4 | User context | M5 | [ ] |
| 5 | Memory management | M5 | [ ] |
| 6 | Conversation history | M3, M5 | [ ] |
| 7 | Prompt templates | M3 | [ ] |
| 8 | Guardrails | M3 (basic), M5 (full) | [ ] |
| 9 | Tool / function calling | M6 | [ ] |
| 10 | Intent classification | M5 | [ ] |
| 11 | Context management | M3 (basic), M5 (full) | [ ] |
| 12 | Response formatting | M4 (rendering), M5 | [ ] |
| 13 | Authentication | M1 (API), M4 (UI) | [ ] |
| 14 | Authorization | M1 (API), M4 (UI) | [ ] |
| 15 | PII protection | M5 | [ ] |
| 16 | Prompt injection protection | M2 (ingestion scan), M3 | [ ] |
| 17 | Fallback handling | M3 | [ ] |
| 18 | Model routing | M6 | [ ] |
| 19 | Audit logging | M1 (auth events), M3, M6 | [ ] |
| 20 | LLM evaluation | M7 | [ ] |

M0 is scaffolding only, so no component is ticked yet.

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

## Carried into M1 (from the M0 security review; none can be fixed before the code exists)

- Database: create a **least-privilege login** (rights on the DocuMind database only) via an init step. The API must not
  connect as `sa`. Use a hex-only generated password and trust the SQL Server certificate explicitly instead of
  `TrustServerCertificate=True`.
- JWT signing key and seed-user passwords: refuse to start if the key is under 32 bytes or looks like a placeholder; add
  `${VAR:?}` guards in compose when they are introduced (they were removed from M0 compose rather than defaulted to empty).
- .NET API: `ForwardedHeaders` trusting only the Docker network, restricted `AllowedHosts`, security headers on the API
  itself (it is published on 127.0.0.1:5080 without nginx), `Cache-Control: no-store` on auth responses.
- TLS termination ADR before the first `Secure` cookie (spec 7 requires HTTPS; nginx currently listens on plain HTTP).
- Python logging: add a masking filter before M3 (nothing logs secrets today; there is no redaction safety net yet).
- Add `permissions-policy` and the other API response headers together with the API security-headers work above.
- CI: add gitleaks (secret scan), `npm audit` and `pip-audit` steps in M1, before seed passwords exist. (They do not need
  Docker, so they are not blocked by the missing local Docker Desktop.)
- M2: add `qdrant_api_key: SecretStr = Field(min_length=32)` to the AI service `Settings` when the Qdrant adapter lands
  (compose only enforces non-empty for the Qdrant key, the RabbitMQ password and the SQL Server password).
- Split the AI worker's settings from the API's: the worker currently needs `INTERNAL_API_KEY` only because both share
  one `Settings` class. Do it in M2 when the worker config diverges.

## Known gaps / follow-ups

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
