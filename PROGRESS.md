# Progress

Workflow per milestone: plan → tests first → build → verify → review → fix → record → report (spec 9.2).
Wait for "go" before starting the next milestone.

## Milestones

| # | Milestone | Status | Notes |
|---|---|---|---|
| M0 | Foundation | in review | `docs/plan/M0.md` |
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
- `IClock` and `ICurrentUser` are deferred to M1 (first real use); M0 ships only what something uses.
- Cross-module convention: modules talk through `DocuMind.<Layer>.Contracts.<Module>`; enforced by `ModuleBoundaries`
  architecture tests (with fixtures proving the rule can fail).
- Python coverage is measured over all of `app/` (98% in M0). Narrow to `core` + `services` (target 85%) in M2/M3
  when those packages have code and adapters are covered by integration tests instead.
- Backend `Dockerfile` build target is `src/DocuMind.Api`; the image has no container HEALTHCHECK (the aspnet image has no
  curl). Compose gates dependents on the infrastructure healthchecks instead.

## Known gaps / follow-ups

- **Docker Desktop is not installed.** `docker-compose.yml` and the four Dockerfiles have never been run; CI's `docker`
  job is their first real check (`compose config` + `compose build`). Install Docker Desktop before M2.
- `gh` is not installed; there are no PRs, branches are merged locally.
- `ai-worker` is an idle placeholder (`app/worker.py`); the RabbitMQ consumer arrives in M2.
- Starlette deprecation warning about `httpx` in `TestClient` (`httpx2`): check licence, then migrate. See `docs/dependencies.md`.
- npm 11 blocked the install scripts of `lmdb` and `msgpackr-extract` (Angular build cache). The build works without
  them; revisit only if cache warnings appear in CI.
- The product README, `docs/architecture.md` (Mermaid) and `docs/threat-model.md` are M7 deliverables; the README is a stub.
