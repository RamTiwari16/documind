# DocuMind – instructions for Claude Code

Permission-aware document Q&A (RAG) chatbot. Full spec: `docs/spec.md` (read it before non-trivial work).
Plan and status: `PROGRESS.md`, `docs/plan/M<n>.md`, `docs/adr/`. Review rules: `docs/review-checklist.md`.

## Non-negotiable rules (spec section 2)

1. **Free tools only.** Check the licence before adding a dependency and list it in `docs/dependencies.md`.
   Banned: MediatR v13+, AutoMapper v15+, FluentAssertions v8+, MassTransit v9+, PyMuPDF, LangChain, LlamaIndex.
2. **No secrets in git.** `dotnet user-secrets`, git-ignored `.env` files, committed `.env.example`.
   The Gemini key lives only in `ai-service/.env`, never in Angular or .NET. Never paste keys into chat.
3. **Security is enforced on the server.** Angular checks are for usability only.
4. **The LLM never decides access.** Permission filtering happens before any text reaches the LLM.
5. **Tests are part of every change.** Unit tests never touch the network, real LLMs, databases or Docker.
6. **Verify library APIs against the official docs** for the installed version. Pin versions. Never invent APIs.
7. **Git:** Conventional Commits, one branch per milestone (`m1-identity-rbac`), merge to `main` only after the
   reviewer approves. Never push unless asked.
8. **Ask before** destructive actions and before changing a fixed decision in spec section 3.
9. Keep `PROGRESS.md` and `docs/adr/` current.

## Layout

```
backend/     .NET 10 modular monolith (Domain ← Application ← Infrastructure, Api on top). Tests in backend/tests.
ai-service/  Python 3.12 FastAPI, ports and adapters: core/ and services/ import only adapters/*/base.py
frontend/    Angular 22: core/ shared/ features/<f>/{data-access,ui,pages}; boundaries enforced by ESLint
docs/        spec, plans, ADRs, threat model (M7), review checklist
.claude/agents/  test-engineer, reviewer, security-reviewer
```

## Commands (all must pass before review)

```
backend:     cd backend && dotnet build && dotnet format --verify-no-changes && dotnet test
             (API integration tests need a real SQL Server: LocalDB on Windows, or DOCUMIND_TEST_SQLSERVER, or Docker. See ADR-005.)
ai-service:  cd ai-service && uv run ruff check && uv run ruff format --check && uv run mypy app eval && uv run pytest --cov
frontend:    cd frontend && npm run lint && npm test && npm run build
compose:     python scripts/check-compose.py docker-compose.yml   (needs PyYAML: use `uv run python` from ai-service/)
release (M7): python scripts/check-docs.py && python scripts/check-dependencies.py   (stdlib only; also run by the ai-service unit tests)
eval (M7):   cd ai-service && uv sync --extra embeddings && uv pip install --require-hashes --no-deps -r eval/requirements-deepeval.txt && uv run --no-sync python -m eval.run_eval
             (real Gemini + the judge; needs ai-service/.env; `--no-judge`, `--limit N`, `--sweep-only` need no quota; nightly job: .github/workflows/eval.yml)
broker (M2): the RabbitMQ tests (`RabbitMq*`, `DocumentBrokerRoundTrip*`) need a broker: set DOCUMIND_TEST_RABBITMQ=host:port:user:password or have Docker
             (Testcontainers). Without either they are SKIPPED (CI sets DOCUMIND_REQUIRE_RABBITMQ=1 so a missing broker fails the run).
             Python: `cd ai-service && uv run pytest -m integration --no-cov` with RABBITMQ_HOST/USER/PASSWORD and QDRANT_URL (QDRANT_API_KEY) set.
migrations:  cd backend && dotnet tool restore && dotnet ef migrations add <Name> --project src/DocuMind.Infrastructure --startup-project src/DocuMind.Api --output-dir Persistence/Migrations
e2e (M4+):   docker compose up -d && npx playwright test
```

`npm test` runs the Angular unit tests (Vitest) and the folder-boundary test (`tools/boundaries.test.js`).
Integration tests that need Docker are marked/segregated and are not part of the unit run.

## Machine notes (Windows 11)

- `uv` was installed with `pip install --user uv`; it is **not on PATH** in some shells. Prefix with
  `PATH="$PATH:/c/Users/Ram/AppData/Roaming/Python/Python313/Scripts"` or call the full path to `uv.exe`.
- **Docker Desktop is installed** (since after M4; M1 to M3 were built without it). Its `resources\bin` folder
  (`C:\Users\Ram\AppData\Local\Programs\DockerDesktop\resources\bin`) is **not on PATH** in agent shells: add it to PATH for the
  session, or `docker pull` and `docker build` fail with "docker-credential-desktop not found". If port 4200 is taken, publish the
  frontend elsewhere with a compose override file kept outside the repo (`ports: !override`). What has run in Docker so far is
  recorded in PROGRESS.md ("M4 close-out: first Docker run").
- `gh` CLI is not installed: merge locally with `git merge --no-ff`.
- SQL Server **LocalDB** (`(localdb)\MSSQLLocalDB`) is installed and is what the API integration tests use here.
- Running the API locally needs secrets in user-secrets (never in a file in git):
  `cd backend/src/DocuMind.Api && dotnet user-secrets set "ConnectionStrings:Default" "..." && dotnet user-secrets set "Jwt:SigningKey" "<64 hex chars>"`
  and, since M6, `Tools:ContextTokenKey` (another 64 hex chars, different from `Jwt:SigningKey` and `AiService:InternalApiKey`; the API refuses to start without it),
  and optionally `Seed:AdminPassword`, `Seed:ManagerPassword`, `Seed:ViewerPassword` plus `Database:MigrateOnStartup=true`.
- In heredocs, backslashes can be collapsed by the shell tool; prefer the Write/Edit tools for files containing `\`.

## Conventions

- C#: file-scoped namespaces, `_camelCase` private fields, warnings are errors, central package versions in
  `backend/Directory.Packages.props`. Handlers implement `ICommandHandler<,>` / `IQueryHandler<,>`; expected failures
  use `Result`, not exceptions. Modules never reach into each other's namespaces in ANY layer; cross-module access
  goes only through `DocuMind.<Layer>.Contracts.<Module>` (enforced by `ModuleBoundaries` architecture tests).
  The Application project references only Domain, the DI abstractions, `Microsoft.EntityFrameworkCore` (for `IAppDbContext`)
  and FluentValidation, never the ASP.NET Core framework, a database provider or Identity.
  **Every command/query declares who may run it** (`[RequiresRole(...)]` or `[RequiresAuthentication]`; only login, refresh
  and logout are anonymous) **and has a validator**; a decorator enforces both around every handler and structural tests
  fail otherwise (ADR-006). New endpoints get a row in `AccessMatrixTests` (401/403/200 for every caller).
  Audit rows are staged with `IAuditTrail.Record` and saved together with the change. Never put secrets, tokens or clear
  emails in audit details (mask with `PiiMask.Email`).
  The API is default-deny (fallback authorization policy): an endpoint is public only with an explicit `AllowAnonymous()`.
- Python: type hints everywhere, mypy strict, `core/` and `services/` never import concrete adapters (enforced by test).
  The API (`Settings`, `.env.example`) and the ingestion worker (`WorkerSettings`, `worker.env.example`) have separate settings: the worker
  parses untrusted PDFs and must never receive the Gemini key or the internal API key (compose gives it no `env_file`; the checker asserts it).
  PDF parsing runs in a killable child process (`SandboxedExtractor`); never call pypdf from the worker process itself.
- Angular: standalone components, signals, `input()`/`output()`. `ui/` and `shared/` never call HTTP: no `HttpClient`
  (static or dynamic import), `fetch` or `XMLHttpRequest` (enforced by lint; `data-access/` is where HTTP lives).
- EF Core migrations are generated code (`Persistence/Migrations/.editorconfig` marks them `generated_code`; that file must
  stay inside `backend/` because the Docker build context is `./backend`). Add a migration for every model change: a test
  fails on pending model changes.
- Secrets are EMPTY in the `.env.example` files on purpose; generate values with
  `uv run python -c "import secrets; print(secrets.token_hex(32))"`. Never reintroduce placeholder secrets.
- The AI service is default-deny: every route except `/health` needs `X-Internal-Api-Key` (middleware, no per-route opt-in).
- Test names describe behaviour: `Viewer_cannot_upload_to_folder`, `test_empty_allowed_folders_returns_no_chunks`.
