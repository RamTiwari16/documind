# Review checklist

Used by the `reviewer` and `security-reviewer` agents (see `.claude/agents/`) on every milestone branch.

- **Correctness:** matches the plan's acceptance criteria and the spec; edge cases handled.
- **Security:** server-side authorization on every endpoint; allowed folders applied before retrieval; no secrets; no PII in logs; uploads validated; output sanitised.
- **Architecture:** layer and module rules respected; no business logic in endpoints or Angular `ui/` components; adapters behind interfaces.
- **Tests:** the required tests from spec section 6 exist and test behaviour, not implementation details; failure and permission paths covered; no network in unit tests; coverage targets met.
- **Code quality:** clear names, small functions, no dead code, no copy-paste duplication, consistent style, no TODO without a note in `PROGRESS.md`.
- **.NET:** async all the way with `CancellationToken`; no N+1 queries; ProblemDetails for errors; a validator for every command.
- **Python:** type hints, mypy clean, no blocking I/O in async code, Pydantic validation at every boundary.
- **Angular:** signals and `input()` / `output()`; `takeUntilDestroyed` or signals for subscriptions; safe markdown rendering; basic accessibility (labels, keyboard use, contrast).
- **Licences:** every new dependency is free and listed in `docs/dependencies.md`.
- **Docs:** README, ADRs and `PROGRESS.md` updated.

## Definition of Done (per milestone)

- All verification commands pass.
- The required tests are written and the coverage targets are met.
- The reviewer approves (and the security-reviewer, where required).
- `PROGRESS.md` and the docs are updated.
- The work is committed and merged to `main`.
- The milestone report is sent.
