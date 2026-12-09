# DocuMind

A permission-aware document Q&A (RAG) chatbot. Admins and Managers upload PDFs into folders; users ask questions in a chat and
get streamed answers with citations (file and page), only from the folders they are allowed to read.

**Problem:** organisations keep PDFs in folders with different access rules, and people cannot quickly ask questions across
the ones they are allowed to read.
**Solution:** DocuMind answers questions from the user's permitted folders only, streams the answer, and cites file and page.
**Safety:** permission filtering happens on the server, before any text reaches the LLM.

Status: milestones M0 to M7 are built and merged locally (nothing is pushed yet). See the
[roadmap](#roadmap) and [what has and has not been run](#what-has-and-has-not-been-run). Plan and history: [PROGRESS.md](PROGRESS.md);
full specification: [docs/spec.md](docs/spec.md).

## Public data only

DocuMind uses the **Gemini API free tier** (with Ollama as a local fallback). Google may use free-tier prompts to improve
its products, so use **public documents only** (for example RBI circulars, government PDFs). Never upload company, client
or personal data.

## Demo

**Placeholder: there are no screenshots or GIF yet.** They will be added once the Docker stack can be recorded: Docker Desktop
cannot start on the development machine at the moment (WSL2 is not enabled), so nothing here was captured. Planned captures:
sign-in, a Viewer's folder list next to an Admin's, an upload becoming Ready, a streamed answer with citations, a question
whose answer lives in a folder the user cannot read (answered "not found"), and the Admin audit page.

## Architecture

```mermaid
flowchart LR
    subgraph untrusted["Untrusted"]
        user["Browser<br/>Angular SPA<br/>token in memory"]
    end

    subgraph internet["Internet"]
        gemini["Gemini API"]
    end

    subgraph host["Docker host"]
        nginx["frontend nginx<br/>host 4200<br/>/api/ only"]

        subgraph trusted["Back end"]
            api[".NET API<br/>host 5080"]
            ai["ai-service<br/>no published port"]
            worker["ai-worker<br/>ingestion"]
        end

        subgraph stores["Stores"]
            sql[("SQL Server")]
            mq[("RabbitMQ")]
            qdrant[("Qdrant")]
        end

        ollama["Ollama<br/>profile local-llm"]
    end

    user -->|"HTTP"| nginx
    nginx -->|"edge"| api
    api -->|"data"| sql
    api -->|"messaging"| mq
    worker -->|"messaging"| mq
    api -->|"ai: /v1/chat SSE"| ai
    ai -->|"ai: /internal/tools"| api
    ai -->|"search"| qdrant
    worker -->|"ingest"| qdrant
    ai -->|"llm"| ollama
    ai -->|"key from ai-service/.env"| gemini
```

The edge labels are Docker network names; every published port is bound to `127.0.0.1`. The Gemini key exists only in the AI
service; the ingestion worker (which parses untrusted PDFs) gets neither the Gemini key nor the internal API key; nginx proxies
`/api/` only, so `/internal` is not reachable through it.

More diagrams, each drawn from the code and with a "where to find it" table: [docs/architecture.md](docs/architecture.md)
(containers and trust boundaries, ingestion, one chat turn, the tool call path, the permission model, authentication and session,
and where the code differs from the spec).

## The 20 components

Each links to the main code. Spec section 6 has the requirements; [PROGRESS.md](PROGRESS.md) has the status of each.

| # | Component | Code |
|---|---|---|
| 1 | System prompting | [`system.v2.j2`](ai-service/app/prompts/system.v2.j2), [`prompt_builder.py`](ai-service/app/core/prompt_builder.py) |
| 2 | RAG | [`chunking.py`](ai-service/app/core/chunking.py), [`ingestion_service.py`](ai-service/app/services/ingestion_service.py), [`retrieval.py`](ai-service/app/core/retrieval.py), [`qdrant_store.py`](ai-service/app/adapters/vectorstore/qdrant_store.py), [`local_e5.py`](ai-service/app/adapters/embeddings/local_e5.py) |
| 3 | RBAC | [`FolderAccessPolicy.cs`](backend/src/DocuMind.Domain/Folders/FolderAccessPolicy.cs), [`FolderAccessAuthorization.cs`](backend/src/DocuMind.Api/Security/FolderAccessAuthorization.cs), [`Folders/`](backend/src/DocuMind.Application/Folders/), [ADR-003](docs/adr/003-folder-access-rules.md) |
| 4 | User context | [`ChatTurnHandlers.cs`](backend/src/DocuMind.Application/Chats/ChatTurnHandlers.cs), [`prompt_builder.py`](ai-service/app/core/prompt_builder.py), [`about-you.component.ts`](frontend/src/app/features/settings/ui/about-you.component.ts) |
| 5 | Memory management | [`Memories/`](backend/src/DocuMind.Application/Memories/), [`memory_rules.py`](ai-service/app/core/memory_rules.py), [`features/settings/`](frontend/src/app/features/settings/) |
| 6 | Conversation history | [`history.py`](ai-service/app/core/history.py), [`rewrite.py`](ai-service/app/core/rewrite.py), [`summary.py`](ai-service/app/core/summary.py) |
| 7 | Prompt templates | [`prompts/`](ai-service/app/prompts/), [`prompt_builder.py`](ai-service/app/core/prompt_builder.py) |
| 8 | Guardrails | [`guardrails.py`](ai-service/app/core/guardrails.py), [`output_filter.py`](ai-service/app/core/output_filter.py), [`direct_replies.py`](ai-service/app/core/direct_replies.py) |
| 9 | Tool / function calling | [`tool_loop.py`](ai-service/app/core/tool_loop.py), [`tools.py`](ai-service/app/core/tools.py), [`tool_turn.py`](ai-service/app/services/tool_turn.py), [`Tools/`](backend/src/DocuMind.Application/Tools/), [`InternalToolsController.cs`](backend/src/DocuMind.Api/Tools/InternalToolsController.cs) |
| 10 | Intent classification | [`intent.py`](ai-service/app/core/intent.py) |
| 11 | Context management | [`context_budget.py`](ai-service/app/core/context_budget.py), [`tokens.py`](ai-service/app/core/tokens.py) |
| 12 | Response formatting | [`citations.py`](ai-service/app/core/citations.py), [`output_filter.py`](ai-service/app/core/output_filter.py), [`shared/markdown/`](frontend/src/app/shared/markdown/) |
| 13 | Authentication | [`Identity/`](backend/src/DocuMind.Application/Identity/), [`AuthController.cs`](backend/src/DocuMind.Api/Identity/AuthController.cs), [`core/auth/`](frontend/src/app/core/auth/), [ADR-002](docs/adr/002-authentication-tokens-and-sessions.md) |
| 14 | Authorization | [`Policies.cs`](backend/src/DocuMind.Api/Security/Policies.cs), [`ToolContextAuthentication.cs`](backend/src/DocuMind.Api/Tools/ToolContextAuthentication.cs), [`security.py`](ai-service/app/api/security.py), [`guards.ts`](frontend/src/app/core/auth/guards.ts) |
| 15 | PII protection | [`pii.py`](ai-service/app/core/pii.py), [`presidio_detector.py`](ai-service/app/adapters/pii/presidio_detector.py), [ADR-018](docs/adr/018-pii-protection-with-presidio.md) |
| 16 | Prompt injection protection | [`injection.py`](ai-service/app/core/injection.py), [`neutralize.py`](ai-service/app/core/neutralize.py), [`output_filter.py`](ai-service/app/core/output_filter.py), [ADR-011](docs/adr/011-answer-safety-on-a-stream.md) |
| 17 | Fallback handling | [`fallback.py`](ai-service/app/core/fallback.py), [`resilient.py`](ai-service/app/adapters/llm/resilient.py) |
| 18 | Model routing | [`routing.py`](ai-service/app/core/routing.py), [`config.py`](ai-service/app/config.py), [ADR-020](docs/adr/020-model-routing-table-and-circuit-breaker.md) |
| 19 | Audit logging | [`Audit/`](backend/src/DocuMind.Application/Audit/), [`AuditLog.cs`](backend/src/DocuMind.Domain/Audit/AuditLog.cs), [`audit.page.ts`](frontend/src/app/features/admin/pages/audit.page.ts), [ADR-012](docs/adr/012-audit-without-text.md) |
| 20 | LLM evaluation | [`ai-service/eval/`](ai-service/eval/), [`eval.yml`](.github/workflows/eval.yml), [ADR-021](docs/adr/021-evaluation-suite.md): two complete real runs on 2026-11-30; **the nightly workflow itself has never run** |

## Tech stack

| Part | What is used |
|---|---|
| Frontend | Angular 22, TypeScript 6, standalone components and signals, Angular Material and CDK, ngx-markdown (parser only) with DOMPurify, an API client generated by orval from the OpenAPI snapshot, Vitest, Playwright, angular-eslint with eslint-plugin-boundaries, served by nginx |
| Backend | .NET 10, ASP.NET Core (MVC controllers), modular monolith with Clean Architecture, EF Core on SQL Server 2022, ASP.NET Core Identity, JWT bearer, FluentValidation, Serilog (JSON logs), RabbitMQ.Client |
| AI service | Python 3.12, FastAPI, pydantic-settings, `uv`, `google-genai` (Gemini), Ollama (fallback and offline), sentence-transformers with `intfloat/multilingual-e5-small` (local embeddings, optional `embeddings` extra), qdrant-client, pypdf, Microsoft Presidio, Jinja2, aio-pika, httpx |
| Data and messaging | SQL Server 2022 Developer, Qdrant, RabbitMQ (document events only; quorum queues and dead-letter queues) |
| Tests | .NET: xUnit v2, NSubstitute, Shouldly, WebApplicationFactory, Testcontainers, NetArchTest, coverlet. Python: pytest, pytest-asyncio, pytest-cov, respx, reportlab, ruff, mypy. Angular: Vitest, Playwright, folder-boundary tests |
| Evaluation | DeepEval 4.3.6 (Apache-2.0; faithfulness and answer relevancy, run through our own LLM port), installed only for an evaluation from a hash-pinned file, never in an image |
| DevOps | Docker Compose, GitHub Actions (`.github/workflows/ci.yml` on pull requests and on pushes to `main`; `.github/workflows/eval.yml` nightly and by hand) |

Licences and the banned list are in [docs/dependencies.md](docs/dependencies.md). There is no LangChain or LlamaIndex: the RAG code is
plain and testable.

## Run it

Needs Docker with Compose v2.24 or later (the `env_file` long syntax). At idle the stack used about 3 GB of RAM when it was last measured (M4). Free ports on the host:
4200 (app), 5080 (API), 1433, 5672, 15672, 6333, and 11434 with the `local-llm` profile.

```bash
cp .env.example .env                        # secrets are EMPTY on purpose: fill in every one
cp ai-service/.env.example ai-service/.env  # add your Gemini key here, and only here (see "Choose the models" below)
# generate a strong secret (64 hex chars) for each one:
uv run python -c "import secrets; print(secrets.token_hex(32))"      # any Python 3 works too: python -c "..."
# MSSQL_SA_PASSWORD and MSSQL_APP_PASSWORD must mix upper, lower, digit and symbol, so use 'Aa1!' + 24 hex chars:
uv run python -c "import secrets; print('Aa1!' + secrets.token_hex(12))"
# SEED_*_PASSWORD (demo users): 12+ chars with upper, lower and digit:
uv run python -c "import secrets; print('Aa1-' + secrets.token_hex(12))"
docker compose up -d --build
docker compose --profile local-llm up -d --build   # also start Ollama
# app: http://localhost:4200   API: http://localhost:5080
# demo users: admin@documind.local, manager@documind.local, viewer@documind.local (passwords = the SEED_*_PASSWORD values)
```

What goes where in the root `.env` (compose refuses to start while any of them is empty):

| Variable | Value |
|---|---|
| `MSSQL_SA_PASSWORD`, `MSSQL_APP_PASSWORD` | `Aa1!` + 24 hex characters (SQL Server's password rules; no `;` `=` `{` `}` `$` quote or space) |
| `RABBITMQ_DEFAULT_USER`, `RABBITMQ_DEFAULT_PASS` | the user is pre-filled; generate the password |
| `INTERNAL_API_KEY` | 64 hex characters (at least 32): the shared secret between the API and the AI service |
| `QDRANT_API_KEY` | 64 hex characters |
| `JWT_SIGNING_KEY` | 64 hex characters: signs the access tokens |
| `TOOLS_CONTEXT_TOKEN_KEY` | 64 hex characters, **different from** `JWT_SIGNING_KEY` and `INTERNAL_API_KEY` (the API refuses to start otherwise): signs the short-lived context tokens used for tool calls |
| `SEED_ADMIN_PASSWORD`, `SEED_MANAGER_PASSWORD`, `SEED_VIEWER_PASSWORD` | `Aa1-` + 24 hex characters: the demo users' passwords |

Do not paste any of these into a chat, an issue or a commit. The demo data is two folders, `Public Circulars` and `Internal Policies`
(the Viewer cannot read the second).

The cookie endpoints check the browser's origin against the address you browse, so `http://localhost:4200` and `http://127.0.0.1:4200` both work.

### Choose the models (required before the chat answers)

Model names are configuration only, so there is no default in the code. In `ai-service/.env`:

- With `GEMINI_API_KEY` set, **both** `LLM_MODEL_MAIN` (answers) and `LLM_MODEL_SMALL` (intent, follow-up rewrite, summaries, tool choice) must be set,
  or the AI service refuses to start. Pick names from Google's current list: <https://ai.google.dev/gemini-api/docs/models>.
- For the Ollama fallback (or Ollama on its own, with no Gemini key) start the `local-llm` profile, run `docker compose exec ollama ollama pull <model>`, and set
  `OLLAMA_MODEL` to that name. An empty `OLLAMA_MODEL` means no fallback.
- `RETRIEVAL_SCORE_THRESHOLD` (default 0.78) decides when a chunk counts as relevant. The M7 evaluation swept 0.70 to 0.90 on a small fictional corpus
  and kept 0.78 ([ADR-021](docs/adr/021-evaluation-suite.md) has the table); measure it on your own documents before changing it.
- The first question after a fresh `docker compose up` can fail until the ingestion worker has downloaded the embedding model
  (about 470 MB, once); ask again in a minute.
- `LLM_ROUTES` (a JSON object) changes which model tier serves a task; `LLM_BREAKER_FAILURES` and `LLM_BREAKER_COOLDOWN_SECONDS` tune the circuit breaker
  ([ADR-020](docs/adr/020-model-routing-table-and-circuit-breaker.md)). Every setting is listed in `ai-service/.env.example`.

### Deploying behind HTTPS (operational requirements)

The stack serves plain HTTP on the loopback interface and carries no certificates ([ADR-004](docs/adr/004-tls-cookies-and-api-security-headers.md)).
For anything beyond a developer machine:

- **Terminate TLS in front of nginx** (reverse proxy, load balancer or ingress). Without it, tokens travel in clear text.
- **Tell nginx who the proxy is** (`set_real_ip_from`, `real_ip_header X-Forwarded-For`, see the commented block in
  `frontend/nginx.conf`). The login and refresh rate limits are per client address; without this every client looks like the
  proxy, so one abuser could lock everybody out of signing in.
- Set the real hostname: `AllowedHosts` (the hosts the API answers to) and `Cors__AllowedOrigins__0` (your `https://` origin).
  Both fail closed: with the defaults the API answers 400 to an unknown host and the cookie endpoints answer 403 to a foreign origin.
- The three demo users are seeded with passwords from `.env`, and the product cannot change a password, unlock, deactivate or delete an account yet
  (threat model R1). Treat the demo accounts as public and do not put real people's data behind them; never reuse the `.env` secrets elsewhere.
- `/internal/tools` is also served on the API's own published port (`127.0.0.1:5080`); it needs the internal key and a context token, and nginx
  does not proxy it. Do not publish port 5080 beyond the host.
- Optional: `Auth__LoginQueueWait` (default `00:00:10`, allowed `00:00:01` to `00:01:00`) is how long a login attempt waits for its
  turn on one account before it is refused without being counted. Only a flood against a single account gets there (ADR-002).
- The password hasher's iteration count is not a setting (raising it is a code change, ADR-002). After one, each account's hash is upgraded
  on its owner's next login; until an account has signed in, it verifies faster than the new-cost dummy hash, so a request for an
  existing, not-yet-upgraded email can be told apart from an unknown one for a while.

## Run the tests

```bash
cd backend    && dotnet build && dotnet format --verify-no-changes && dotnet test
cd ai-service && uv run ruff check && uv run ruff format --check && uv run mypy app eval && uv run pytest --cov
cd frontend   && npm run lint && npm test && npm run build
python scripts/check-compose.py docker-compose.yml     # needs PyYAML: run it with `uv run python` from ai-service/
python scripts/check-docs.py && python scripts/check-dependencies.py   # relative links in the documents; docs/dependencies.md against the manifests and lock files (standard library only)
```

- The API integration tests need a real SQL Server: LocalDB on Windows, or `DOCUMIND_TEST_SQLSERVER`, or Docker (Testcontainers)
  ([ADR-005](docs/adr/005-integration-tests-use-real-sql-server.md)).
- The RabbitMQ tests (`RabbitMq*`, `DocumentBrokerRoundTrip*`) need a broker: set `DOCUMIND_TEST_RABBITMQ=host:port:user:password` or have Docker.
  Without either they are skipped (CI sets `DOCUMIND_REQUIRE_RABBITMQ=1`, so a missing broker fails the run).
  The Python broker and Qdrant tests: `cd ai-service && uv run pytest -m integration --no-cov` with `RABBITMQ_HOST`, `RABBITMQ_USER`, `RABBITMQ_PASSWORD`
  and `QDRANT_URL` (`QDRANT_API_KEY`) set.
- Unit tests never touch the network, a real LLM, a database or Docker.
- End to end (Playwright, real browser): start the stack with `docker compose up -d`, then `cd frontend && npx playwright test` with
  `E2E_ADMIN_PASSWORD`, `E2E_MANAGER_PASSWORD` and `E2E_VIEWER_PASSWORD` set to the seed passwords (details in [frontend/e2e/README.md](frontend/e2e/README.md)).
  The one test that asks a real model is skipped unless `E2E_STACK=full` and `E2E_REAL_LLM=1` are set.

### Evaluation (optional)

```bash
cd ai-service
uv sync --frozen --extra embeddings
uv pip install --require-hashes --no-deps -r eval/requirements-deepeval.txt   # DeepEval, outside the lock (ADR-021)
uv run --no-sync python -m eval.run_eval --sweep-threshold
```

This is component 20: 29 fixed questions run through the real pipeline (real chunking, real local embeddings, real prompts and guardrails, a real Gemini
model), with metrics and thresholds (`eval/thresholds.yaml`), and a hard check that **permission leakage is 0**. It needs a Gemini key (`GEMINI_API_KEY`) and the two
model names in `ai-service/.env`, uses part of the free-tier quota (a full run took 20 to 30 minutes and about 140 model calls, over 80 of them the judge's), and downloads the embedding model
once (about 470 MB). `--no-judge`, `--limit N` and `--sweep-only` need less or no quota; the report goes to `ai-service/eval/reports/` (git-ignored).

On 2026-11-30 two complete runs of `gemini-3.1-flash-lite` gave permission leakage 0, retrieval hit rate 1.00, refusal accuracy 0.97, answer-contains rate 0.92, faithfulness 1.00
and answer relevance 0.85 to 0.89; the same two cases missed both times. The thresholds were set from those runs and are **provisional**. What the numbers do and do not show is in
[ADR-021](docs/adr/021-evaluation-suite.md). A scheduled and manual GitHub Actions workflow, [`.github/workflows/eval.yml`](.github/workflows/eval.yml), is the nightly run; it needs the
`GEMINI_API_KEY` secret (best as an environment secret on a protected `evaluation` environment, with a quota-capped key). The code is on GitHub since 2026-12-03, but
**the workflow has never evaluated anything**: until 2026-12-09 it failed before its first step (fixed), and without the secret it skips.

### What has and has not been run

Taken from [PROGRESS.md](PROGRESS.md); nothing below is a claim about the current commit unless it says so.

- **Unit and integration suites** ran at each milestone. At the M6 merge: Python 2,794 tests (98.61% coverage), .NET Domain 376, Architecture 64,
  Application 830, Integration 753 (broker tests excluded in that run), Angular 971 plus 58 architecture tests, compose checker 53 of 53.
  The .NET integration tests ran on LocalDB, not on a TCP SQL Server.
- **The Docker stack** first ran on 2026-11-18 (images built, 26 of 26 smoke checks through nginx, including a real PDF reaching Ready with the
  real embedding model). The Playwright suite ran against Docker and nginx in M4b and M5 (55 passed, 1 skipped at M5, 2026-11-24), and again on **2026-12-09**
  against a fresh stack built the way the CI `docker` job builds it: 56 passed, 1 skipped (the real-model test), and the 4 failures in `e2e/tools.spec.ts`, which
  ran for the first time, were test-helper bugs (fixed; 5 of 5 pass). On **2026-12-01** Docker Desktop started and the stack was built and run again for the first time since M5: all containers came up
  (after a start-up race on a restart, see PROGRESS.md), the app and the API answered, nginx does not forward `/internal` (a browser gets the Angular page, a POST gets 405;
  the API's own port answers 401 without the key), the admin screens and two real chat turns were driven in a browser, and Qdrant, the local embedding model and Gemini all
  took part in a real turn. The M6 tool path has still not been run end to end.
- **The real Gemini model** ran the intent, rewrite, summary and tool-choice schemas and several full turns, but on the final M5 code only about half of the
  real-model checks ran because the free-tier quota ran out. On 2026-12-01 it answered a first question and then, for a follow-up, returned `503 Service Unavailable`
  to every call for about 17 seconds: the circuit breaker opened after five failures and the person saw the fixed "not available right now" message. That is the
  breaker's first run against a failing real model. The Ollama fallback has never run (no local model is configured). The free tier's own latency is the main cause of
  slow answers: the same call took from 1 second to 58 seconds ([ADR-023](docs/adr/023-answer-display-earlier-rewrite-and-dropdowns.md)).
- **GitHub Actions** first ran after the push of 2026-12-03, and every run failed: `backend`, `ai-service` and `ingestion-integration` passed, `frontend`
  (new npm advisories), `secret-scan` (fake test values), `docker` (a Compose v5 output change) and the nightly evaluation (a step before the checkout) did not.
  The causes are fixed (PROGRESS.md, "CI on GitHub"), plus a `filelock` advisory found by the next run. **CI is green on `main` since 2026-12-09** (commit `cc258d7`:
  `backend`, `ai-service`, `frontend`, `secret-scan`, `ingestion-integration` and `docker`, which builds the images, starts the stack, runs the smoke tests and the whole
  Playwright suite). The nightly evaluation skips until its `evaluation` environment and secret are set up (R28).
- **The evaluation** ran locally twice on 2026-11-30 against real Gemini (above). Not covered: Qdrant itself (the evaluation uses an in-memory store), the tools, and the
  nightly workflow in GitHub Actions.

## Security and threat model

The full threat model is [docs/threat-model.md](docs/threat-model.md) (assets, threats, mitigations and 33 ranked remaining risks, with the test or code that proves each control). The
headline controls below are the ones that can be checked in the code:

- **Access is decided on the server, before the model sees text.** .NET reads the caller's folders from SQL and sends `allowedFolderIds`; the AI service filters
  the vector search by them, re-checks every returned hit, and returns nothing for an empty list. .NET then checks every cited document again before the
  citation reaches the browser. The classifier and the model never decide access ([ADR-003](docs/adr/003-folder-access-rules.md),
  [ADR-011](docs/adr/011-answer-safety-on-a-stream.md)). An unreadable folder answers 404, the same as a missing one.
- **Tools are read-only and double-checked.** The AI service offers only the tools the role has; .NET re-reads the user's role, lock state and chat ownership from
  the database on every call. The context token is HS256 with its own key and audience, lives at most 120 seconds, carries no role, and is never logged
  ([ADR-019](docs/adr/019-tools-and-the-context-token.md)). The AI service refuses every request without the internal key (default deny).
- **Untrusted text is fenced.** Document chunks, tool results, memories and summaries go into delimiters, are neutralised and are declared data in the prompt;
  uploaded documents are scanned for injection patterns and flagged for the Admin.
- **The output is filtered while it streams.** Images, HTML, external links, unknown citation numbers and a per-request canary are caught; an answer with no valid
  citation is blocked. Bare domains and e-mail autolinks can still pass the server filter, so the Angular renderer sanitises with DOMPurify and allows only
  `http(s)` links ([ADR-014](docs/adr/014-rendering-answers-and-streaming-client.md)).
- **PII is masked** (Aadhaar, PAN, e-mail, phone via Presidio) in answers and in the AI service's logs. This is defence in depth, with listed gaps
  ([ADR-018](docs/adr/018-pii-protection-with-presidio.md)). **The audit log holds ids, counts, flags and timings, never question or answer text** ([ADR-012](docs/adr/012-audit-without-text.md));
  this departs from the wording of spec component 19 and awaits the owner's confirmation.
- **Rate limits:** login 10 a minute per address (plus a per-account lock-out after 5 failures for 15 minutes), refresh 30, uploads 20 a minute per user with 3 in flight,
  chat 20 messages a minute per user with 2 streams at once; nginx also limits upload starts and connections.
- **Headers:** the API sets `nosniff`, `Referrer-Policy: no-referrer`, a `default-src 'none'` CSP, `X-Frame-Options: DENY`, a restrictive `Permissions-Policy` and `no-store` on `/api`;
  nginx sets a CSP (`script-src 'self'`, `frame-ancestors 'none'`), `nosniff` and `no-referrer`. TLS is not in the stack (see the HTTPS section).
- **Sessions:** a 15-minute access token kept in memory, a rotating refresh token in an `HttpOnly`, `Secure`, `SameSite=Strict` cookie, whole-family revocation on reuse, and a
  security-stamp check on every request so a role change applies at once ([ADR-002](docs/adr/002-authentication-tokens-and-sessions.md)).
- **Uploads:** PDF signature check (not just the extension), a size cap, random storage names, a SHA-256 the worker verifies, and parsing in a killable child process.
- **Secrets:** none in git; compose refuses to start with an empty secret; the Gemini key is only in `ai-service/.env`; the worker holds neither the Gemini key nor the internal key.

Known remaining risks (the threat model ranks 33 of them): one shared RabbitMQ login for the API and the worker; the ingestion worker can write the `models` volume
the AI service loads its embedding model from, so a compromised worker could replace the model (R4, open: the owner has not decided how to close it);
`/internal` on the API's published port; stored chat history readable by its owner after a folder grant is revoked; no Admin way to reset a password, unlock or deactivate an
account yet (R1, rated High); an injection scan that is pattern based; the nightly evaluation job holds the Gemini key without a protected environment (R28); and
Google's right to use free-tier prompts.

## Roadmap

- [x] M0 Foundation: repo structure, Compose, health endpoints, CI, architecture tests
- [x] M1 Identity and RBAC: login, refresh, roles, folders and grants, audit of auth events
- [x] M2 Documents and ingestion: upload, outbox, RabbitMQ, worker, Qdrant, injection scan
- [x] M3 Ask with RAG: chat over SSE, filtered retrieval, threshold fallback, Gemini with Ollama fallback, citations, output filter
- [x] M4 Angular app: login, folders, upload, streaming chat with Stop and citations, admin pages (and the console look, M4b)
- [x] M5 Smart features: user context, memories, intent classification, history summary, Presidio PII masking
- [x] M6 Tools and model routing: read-only tools, context token, routing table, circuit breaker
- [x] M7 Evaluation and release: the evaluation (runner, 29-case dataset, metrics, thresholds from two real runs, nightly workflow), this README, `docs/architecture.md`,
  `docs/threat-model.md`, `docs/dependencies.md`, two small fixes from the first Docker run ([ADR-022](docs/adr/022-start-up-gate-and-data-protection-keys.md)) and two review rounds of the whole repository

Not yet done (honest list):

- [ ] Admin reset password, unlock, deactivate and revoke sessions (an SQL statement in ADR-002 unlocks a locked account; nothing helps after a stolen password)
- [ ] Per-service RabbitMQ logins and a signed upload message (ADR-007)
- [ ] Real screenshots and a demo GIF
- [ ] A recorded end-to-end run of the Docker stack and the Playwright suite on the final code (blocked: Docker Desktop cannot start on the development machine)
- [ ] A first run of the GitHub Actions workflows
- [ ] A protected `evaluation` environment and a capped Gemini key for the nightly run, and page-2 cases in the evaluation dataset
- [ ] Retrieval quality for table-of-contents pages, OCR for scanned PDFs, duplicate detection
- [ ] A second, internal-only listener for `/internal/tools`

## Licence

[MIT](LICENSE), copyright 2026 Ram Tiwari.
