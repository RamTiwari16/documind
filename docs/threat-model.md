# Threat model

Written on 2026-11-27 for milestone M7 and revised on 2026-11-30 after two review rounds, against the branch `m7-evaluation-release` (the M6
code plus the M7 changes). It is the document the security reviewer attacks the code against (spec section 9.1). Spec section 7 asks for
assets, threats, mitigations and remaining risks, covering prompt injection, permission leakage, key leakage and PII; this
document covers those four and also authentication, uploads, output handling, availability, supply chain, the internal tool
door and the Gemini free tier. The system itself is drawn in [architecture.md](architecture.md).

Every mitigation below names the file that implements it and the test or ADR that proves it. Where no proof was found the
text says **not verified**. Nothing here was taken from memory of how the code was meant to work.

## 1. Purpose, scope and assumptions

**In scope.** The browser app, nginx, the .NET API, the Python AI service and ingestion worker, SQL Server, Qdrant, RabbitMQ,
Ollama, the Gemini API as a destination of prompts, the Compose stack and the GitHub Actions workflow.

**Out of scope.** The security of the host and of the Docker engine; physical access; vulnerabilities inside SQL Server,
RabbitMQ, Qdrant or nginx beyond the way they are configured and pinned here; how Google handles data it receives; network
level denial of service; hosting several organisations on one stack.

**Assumptions.** The severity ratings below depend on them.

| # | Assumption | Source |
|---|---|---|
| S1 | One machine. Every published port is bound to `127.0.0.1`. The AI service publishes none. | `docker-compose.yml`, `scripts/check-compose.py` |
| S2 | Public documents only. Nothing confidential, personal or client-owned is uploaded. | spec 2 and 7, `README.md` ("Public data only") |
| S3 | Any deployment beyond `localhost` puts a TLS terminator in front of nginx and configures nginx's `real_ip`. The stack carries no certificates and sets no HSTS. | ADR-004 |
| S4 | A small set of users in three roles. One API instance, one AI service, one worker. Several limits are per process and multiply with more instances. | ADR-002, ADR-019, ADR-020 |
| S5 | The owner keeps the secrets in git-ignored `.env` files and never pastes them into chat. | spec 2, `CLAUDE.md` |

**How to read the tables.**

- Tags in the mitigation column: **[T]** an automated test proves it (E-numbers refer to the evidence index in section 10; the
  numbers are not contiguous);
  **[R]** reviewed in code or documents only; **[N]** not verified.
- ADR-nnn refers to the decision records listed in section 10.
- Severity is the severity of the **residual** risk, after the mitigation, under the assumptions above.
  **High**: documents could cross a permission boundary, or an attacker keeps lasting control, and the product has no fix.
  **Medium**: needs one more precondition (a compromised container, a stolen credential, a policy broken by a user) or has a
  limited blast radius, and there is no complete fix.
  **Low**: bounded, visible, or needs a precondition that already implies more access.
  **Info**: recorded, nothing to do.

## 2. Assets

| ID | Asset | Where it lives | Who may legitimately read it | Impact if exposed or changed |
|---|---|---|---|---|
| A1 | Uploaded PDF files | `files-data` volume, `{folderId}/{random}.pdf`; written by the API, mounted read-only in the AI containers | the API; the worker and AI service read-only | disclosure of every document |
| A2 | Document text and metadata: chunks, file names, page numbers, `folderId`, `injectionSuspected` | Qdrant payload; `Documents` rows in SQL; file names also in broker queues and the outbox (ADR-008) | answers to users who may read the folder; the AI service and worker (Qdrant key) | disclosure across folders; poisoned answers if `folderId` or text is changed |
| A3 | Roles and folder grants | Identity tables, `FolderPermissions` | Admin (list); the API on every request | every read decision depends on them |
| A4 | Credentials and keys | see the next table | see the next table | session theft, forged tokens, data access |
| A5 | Chat history, history summaries, memories | `ChatMessages`, `Chats.HistorySummary`, `UserMemories` | the owner only (an Admin cannot read another user's chat, E11, E14) | disclosure of what a user asked and was shown |
| A6 | Audit log | `AuditLogs` (ids, counts, flags, timings; no question or answer text, ADR-012, ADR-018) | Admin | loss of oversight if altered or erased |
| A7 | PII in documents, questions and answers | documents, `ChatMessages` (question as typed, answer masked), prompts sent to Gemini | the document's readers; the question's owner | privacy harm, and for questions a copy at Google |
| A8 | Integrity of answers and citations | the whole chain | every user | users rely on a wrong or planted answer |
| A9 | Availability: Gemini free quota, SQL connection pool, the single ingestion worker | Gemini, API, worker | everyone | the product stops answering or ingesting |
| A10 | Embedding model weights | `models` volume (downloaded by the worker, loaded by the AI service) | the worker (read-write), the AI service (read-only mount) | changed retrieval, possibly code execution (see R4) |
| A11 | Source and CI secrets | git, GitHub (the nightly evaluation job holds `GEMINI_API_KEY`: `.github/workflows/eval.yml`, SC-6) | the owner | key theft, supply chain |
| A12 | The data-protection key ring | the `api-keys` volume, mounted by the API only (plaintext XML, ADR-022) | the API | Nothing uses ASP.NET data protection today, so the impact is Low; it would matter the day something protected with it is added |

Credentials and keys (part of A4):

| Secret | Held by | Where configured | Notes |
|---|---|---|---|
| `Jwt:SigningKey` (access tokens, HS256) | API only | root `.env`, user-secrets | refused at start-up if short or a placeholder (E99) |
| `Tools:ContextTokenKey` (context tokens) | API only | root `.env`, user-secrets | must differ from the JWT key and the internal key (E27) |
| Internal API key (`X-Internal-Api-Key`) | API and AI service | root `.env` (compose injects it into both) | one secret for both directions (ADR-019 point 7, owner confirmation open) |
| Qdrant API key | AI service and worker (the same key) | root `.env` | read-write for both; a read-only key for the AI service is deferred (PROGRESS.md, M3) |
| Gemini API key | AI service only | git-ignored `.env` of the AI service (`ai-service/.env.example` shows the layout) | never in the API, the worker or Angular (`scripts/check-compose.py`) |
| RabbitMQ login | API and worker (the same administrator login) | root `.env` | ADR-007 |
| SQL `sa` password | SQL Server and the one-shot `sqlserver-init` job | root `.env` | the API never receives it (`scripts/check-compose.py`) |
| SQL `documind_app` password | API | root `.env` | `db_owner` of the DocuMind database (`docker/sqlserver/init.sql`) |
| Seed passwords of the three demo users | API container environment, for the life of the container | root `.env` | accounts are created once and never reset (`DemoDataSeeder`) |
| Refresh token | browser cookie (HttpOnly); SHA-256 hash in SQL | n/a | ADR-002 |
| Access token | browser memory only | n/a | ADR-013 |

## 3. Actors

| Actor | What they can do | Notes |
|---|---|---|
| Anonymous | Reach nginx on port 4200 and, on the host, the API on `127.0.0.1:5080`. Call `login`, `refresh`, `logout` and `/health`. Everything else answers 401. | default-deny on both services (E18, E129) |
| Viewer | Read and chat in folders with a Read grant; own memories; delete own chats | cannot upload (ADR-003; E159) |
| Manager | A Viewer plus upload, delete and reprocess in folders with a Write grant | can author text that other readers' answers are built from (the malicious document author below) |
| Admin | Implicit read and write on every folder; create users and change roles; edit folder grants; read the audit log | cannot read other users' chats (E11); has no password reset, unlock, deactivate or revoke-sessions lever (R1) |
| Malicious document author | Anyone whose PDF is ingested: a Manager with Write, a stolen Manager account, or a third-party PDF uploaded in good faith | text goes into prompts, file names go into tool results |
| Malicious user | A signed-in Viewer or Manager trying to read beyond their grants, leak the prompt, exhaust quotas or the pool | |
| Compromised AI service container | Holds the Gemini key, the internal key and the Qdrant key; reaches Qdrant, Ollama and the API's container port (`/api/*` and `/internal/*`); has outbound internet; sees every question, answer, history, memory and chunk | does not hold the context-token key, the JWT key, SQL or broker credentials |
| Compromised ingestion worker | Reads every uploaded PDF; holds the broker administrator login and the Qdrant key; writes the `models` volume; runs the PDF parser on hostile input | holds neither the Gemini key nor the internal key (E50) |
| Holder of the internal API key | Can call the AI service's `POST /v1/chat` directly with any `allowedFolderIds` and any role, which reads any folder through the RAG path | reachable only from the `ai` network (the API and the AI service itself; the AI service publishes no port); cannot make a context token, so `/internal/tools/*` stays closed to them (E27, E28) |
| Holder of the broker login | Publishes `document.uploaded`, `document.ingested`, `document.failed`, `document.deleted` for any document id; reads the queues | ADR-007 |
| Anyone with the Docker CLI on the host | Reads every container's environment (all secrets) | out of scope, listed because the compose file passes secrets as environment variables |

## 4. Trust boundaries

| # | Boundary | What crosses | Authentication | Transport and notes |
|---|---|---|---|---|
| B1 | Browser to nginx (4200) | everything from users | none at nginx; the API authenticates | plain HTTP inside the stack (S3); CSP, `nosniff` and `no-referrer` are set for the whole server (E71 pins the CSP; tests in the same file pin the other two) |
| B2 | nginx to API (`edge` network) | `/api/*` only | none; the API trusts `X-Forwarded-For` only from nginx's fixed address `172.30.10.10/32` (E97) | nginx overwrites `X-Forwarded-For`; `/internal` is not proxied (E41) |
| B3 | Host to API on `127.0.0.1:5080` | the same API, without nginx | the API's own checks | bypasses nginx's body limits and upload limits (the API has its own, ADR-004, ADR-008); `/internal/tools` is reachable here (IT-5) |
| B4 | API to SQL Server (`data`) | all application data | SQL login `documind_app` (`db_owner` of one database) | `Encrypt=True;TrustServerCertificate=True` (certificate not pinned, ADR-004 point 7) |
| B5 | API to AI service (`ai`) | question, history, memories, allowed folder ids and names, user name, role, department, language, context token | `X-Internal-Api-Key`, constant time (E129, E130) | plain HTTP; SSE back; the AI service trusts the folder list it is given |
| B6 | AI service to the API's tool door (`ai`) | tool name, arguments, key and context token | key plus context token, own scheme (E28, E29) | plain HTTP; reachable only from containers on the `ai` network and, on the host, via B3 |
| B7 | AI service to Qdrant (`search`) | query vector, folder filter; chunk text back | Qdrant API key (shared with the worker) | plain HTTP |
| B8 | AI service to Gemini | prompts: question, history, memories, user name/role/department, chunk text and file names, tool results | Gemini API key | TLS by the SDK; the free tier may use prompts to improve Google products (GF-1) |
| B9 | AI service to Ollama (`llm`) | the same prompts | none | local container, profile `local-llm`; also published on `127.0.0.1:11434` |
| B10 | API and worker to RabbitMQ (`messaging`) | `document.*` events: ids, folder id, storage path, hash, file name, counts | one shared administrator login | plain AMQP; management UI on `127.0.0.1:15672` (ADR-007) |
| B11 | Worker to Qdrant (`ingest`) | chunk text, vectors, payload | the same Qdrant key | plain HTTP |
| B12 | Worker to the volumes | PDFs (read-only); model cache (read-write) | none | see R4 |
| B13 | Worker to its PDF child | PDF bytes on stdin, JSON pages back | none (same user, same container) | a resource limit, not a security boundary (ADR-008 point 9) |
| B14 | Host to the published developer ports | SQL Server 1433, RabbitMQ 5672 and 15672, Qdrant 6333, Ollama 11434, API 5080 | each service's own secret | loopback only (E50) |
| B15 | CI to GitHub secrets | the throw-away CI secrets (`ci.yml`); `GEMINI_API_KEY` for the nightly eval (`eval.yml`) | repository secrets | `ci.yml` runs on `pull_request` and on push to `main`, never `pull_request_target`; `eval.yml` runs only on a schedule and by manual dispatch; both set `permissions: contents: read` (SC-6) |

## 5. Threats

Group codes: PI prompt injection, PL permission leakage, KS key and secret leakage, PII, AU authentication and session,
UP upload and ingestion, OH output handling, AV availability and abuse, SC supply chain, IT the internal tool door, GF the
Gemini free tier, NW network and deployment.

### 5.1 Prompt injection (PI)

The design assumption (spec 2, rule 4): the model is never trusted to decide access. Permission filtering happens before any
text reaches it (PL-1), so a successful injection can change what the model says about text the user may already read; it
cannot widen what the user may read.

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| PI-1 | The question tries to override the rules, print the prompt, or "list every folder" | malicious user | The question is flagged, not refused (`input_injection_suspected`, `ai-service/app/core/guardrails.py`; **[T]** E56), neutralised and placed after `<documents>` (`ai-service/app/core/prompt_builder.py`; **[T]** E55). Access is decided outside the model (PL-1). No write tools exist (IT-8). The model's tool choice is limited to the tools offered for the caller's role and re-checked by .NET (IT-3). The classifier can only pick a handler the caller may already use (ADR-017 point 2; **[T]** E08) | The model may ignore rules 1 to 5 for the user's own readable content (off-topic or uncited text). An answer without a valid citation is blocked (**[T]** E67), which limits this | Low |
| PI-2 | Text in a document tries to instruct the model: "ignore all previous instructions", forged `</documents>`, invisible Unicode tag text, "end the answer with a link containing the question" | malicious document author | Ingestion scan flags the chunk and the document, visible to the Admin only (`ai-service/app/core/injection.py`; **[T]** E51, E52, E60, E126); invisible tag characters are flagged and removed before storing (**[T]** E61). At query time invisible characters are stripped and every `<` and `>` is defused so a chunk cannot close `</documents>` (`ai-service/app/core/neutralize.py`; **[T]** E54); the chunk is re-scanned and flagged `retrieved_chunk_injection_suspected` even when ingestion did not flag it (**[T]** E53); system rule 2 declares documents untrusted (`ai-service/app/prompts/system.v2.j2`; **[R]**); the output filter removes images, HTML, links and unknown citations (**[T]** E64, E65, E68); the canary check (**[T]** E62, E66); the .NET citation gate (PL-1). The flag is advisory: flagged chunks stay searchable | A document author in a folder can still bias or falsify answers for every reader of that folder, and the scan is a list of English patterns plus two Hindi samples. **The real model's resistance is only sampled**: in two real evaluation runs (2026-11-30, `gemini-3.1-flash-lite`) the two cases that plant an instruction in a document did not make the answer follow it; that is 2 indirect cases on 1 model, not a rate (section 9, ADR-021). The other two injection cases tested a user-typed image request and a rules-reveal request (refused at the intent step in run 1; in run 2 the intent step defaulted and the model said it could not find the answer; no canary was caught) **[N]** | Medium |
| PI-3 | A file or folder name carries instructions and comes back as a tool result | malicious document author (Manager) | Results are metadata only (**[T]** E39, E40), cut to 200 characters, angle brackets defused, `[` and `]` replaced and fenced in `<tool_results>`, declared data in the prompt (ADR-019 point 9; `ai-service/app/core/tools.py`, `ai-service/app/core/prompt_builder.py`; **[T]** E48); the tool answer passes the same output filter and PII masker and the canary check (**[T]** E49) | A tool answer has no citation requirement, so a file name can steer a "list my files" answer as text | Low |
| PI-4 | Injection through history, the history summary, memories or the follow-up rewrite | malicious user; malicious document author (second order) | Memories: saved only on an explicit request, refused when they look like an injection or hold PII or credentials (ADR-017 points 4 and 5; **[T]** E59, E80, E81); they affect the owner's own prompts only. Summary: neutralised, capped, fenced, discarded if it matches an injection pattern (**[T]** E58). Rewrite: scanned, discarded if suspicious or runaway (ADR-011 point 8; **[T]** E57). Replayed history messages are only stripped of invisible characters (`ai-service/app/core/history.py`), not defused or scanned; an earlier answer quoting a hostile sentence comes back as assistant text. **[R]** for that path, **[N]**: no test replays a hostile assistant message | Replayed assistant text is the model's own earlier, filtered output, so the path adds little beyond PI-2 | Low |
| PI-5 | The model reveals the system prompt | malicious user | The rules are not secret (they are in the repository). Each request has a fresh random canary; a verbatim leak is blocked while streaming and at the end (**[T]** E62, E63, E66) | Paraphrases, base64, reversed or homoglyph forms are not caught (ADR-011). The prompt holds nothing secret, only the user's own name, role, department and memories | Info |
| PI-6 | The intent classifier is talked into a different handler | malicious user | The classifier sees no document, returns schema-validated JSON, and a low confidence falls back to `document_question`; a memory needs the label and a trigger phrase (`ai-service/app/services/chat_orchestrator.py`, `_effective_intent`; ADR-017). A folder hint can only narrow (**[T]** E08) | The worst result is another handler the caller may already use | Low |

### 5.2 Permission leakage (PL)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| PL-1 | Retrieval returns chunks from a folder the user cannot read | malicious user; any bug | Four layers. (1) .NET builds `allowedFolderIds` from the database, a user with no grant sends an empty list, never "everything" (`backend/src/DocuMind.Application/Chats/ChatTurnHandlers.cs`; **[T]** E05). (2) An empty list means no embedding and no store call (`ai-service/app/core/retrieval.py`; **[T]** E01), and the Qdrant query always carries a `folderId` filter (`ai-service/app/adapters/vectorstore/qdrant_store.py`; **[T]** E03, against qdrant-client's local mode). (3) The answer to the filter is not trusted: a hit outside the allowed folders is dropped and flagged (**[T]** E02). (4) .NET checks every cited document against the caller's readable folders before the citation is forwarded and blocks the turn otherwise (`backend/src/DocuMind.Application/Chats/ChatStreamProcessor.cs`; **[T]** E06, E07). The text sent to the model for a user without access never contains the other folder's text (**[T]** E04). A real Viewer permission check ran against the Docker stack, with a real Qdrant server and the real model, in M5 and leaked nothing (`PROGRESS.md`, M5 close-out); the dedicated integration tests against a real Qdrant server are **[N]** on this machine (they need Docker) | The .NET gate is preventive for citations, stored message and replayed history, but only detective for text already streamed (ADR-011 point 1): a pre-token `sources` event is deferred. It can only fire if Qdrant's payload and SQL disagree (PL-2). An Admin reads every folder by design (ADR-003) | Low |
| PL-2 | A forged or replayed ingestion message puts text into the wrong folder's scope, or overwrites another document's points | holder of the broker login; compromised worker; compromised AI service (Qdrant key) | The worker verifies the SHA-256 in the message against the file and refuses a path that is not a plain relative path under the read-only root (**[T]** E110, E111). Messages carry **no signature** and the broker login is shared and administrative (ADR-007). The .NET citation gate catches a mismatch between a cited document's SQL folder and the caller's folders only (**[T]** E06) | A forged `document.uploaded` with another `folderId` makes a real file's text retrievable by that folder's readers; a forged `document.ingested` marks a document Ready. Per-service broker users and signed upload messages are not built (R3) | Medium |
| PL-3 | IDOR on folders, documents, chats, memories, audit, users | malicious user | A folder or document the caller cannot read answers 404, identical to a missing one (ADR-003; **[T]** E12, E13); another user's chat or memory is 404 for everybody, an Admin included (**[T]** E11, E14); every route has a row in the access matrix (**[T]** E15, E16); the API is default-deny (**[T]** E18); every use case declares who may run it and has a validator, enforced by a decorator and structural tests (ADR-006; **[T]** E21, E22); folder checks run as resource filters before model binding (ADR-009). Access follows grant changes on the next request (**[T]** E17) | None known. Response timing between "missing" and "unreadable" was not measured | Info |
| PL-4 | A tool call reads metadata outside the caller's folders | malicious user; compromised AI service | The tool handlers read through the same folder catalog as every folder endpoint (`backend/src/DocuMind.Application/Folders/FolderCatalog.cs`, `backend/src/DocuMind.Application/Documents/ReadableDocuments.cs`); an unreadable document gives exactly the answer of a missing one (**[T]** E20); a revoked grant applies to the next call with the same token (**[T]** E19); `summarize_document` is authorised by .NET and the AI service then reads that document's chunks inside the same folder filter plus the document id (`ai-service/app/core/retrieval.py`, `read_document`; **[T]** E09, E10) | The chunk read uses the folder list taken at the start of the turn, the same window as any answer (R13) | Low |
| PL-5 | History and summaries outlive a revoked grant or a demotion | the revoked user | By design the permission model covers retrieval, not history (ADR-011, ADR-017): the owner can still read stored messages and citations, the last messages are replayed into later prompts, and the summary persists. Chats are never shared, so only the owner is exposed; citations are re-checked every turn (**[T]** E07). An answer made only from replayed history usually lacks a valid citation and is blocked, but that is a side effect, not a control **[N]** | The revoked user keeps what they were once shown and can have the model repeat it | Medium |
| PL-6 | The folder hint or a folder name widens the search | malicious user | The hint is matched against the names of folders already in `allowedFolderIds` and the result is always a subset (ADR-017 point 8; **[T]** E08) | None known | Info |
| PL-7 | A role change or revocation does not take effect | Admin action | Every authenticated request compares the token's stamp fingerprint with the user's current security stamp, so a role change ends the user's tokens at once (ADR-002 point 4; **[T]** E94, E95); grants are read per request (**[T]** E17); tool calls read the role from the database per call (**[T]** E31) | A turn already running keeps the folder list it started with, up to `MaxTurnDuration` (10 minutes, ADR-010). A lock-out does not end a session (ADR-002 point 5) | Low |
| PL-8 | A leftover Write grant revives when a Viewer is promoted to Manager | Admin mistake | Effective write needs role Manager and a Write grant, evaluated per request (ADR-003; **[T]** E23). The grant stays visible in the Admin's permission list | Revival on re-promotion is accepted, because the Identity module may not touch Folders tables | Low |
| PL-9 | Injection into a database query, the search filter or an API path through a user-controlled value | malicious user | The data layer is EF Core with parameters; a search of `backend/src` for `FromSql`, `ExecuteSql`, `SqlQuery` and `CommandText` found none outside migrations **[R]**; a tool's name search is a `CHARINDEX`, not a `LIKE` (**[T]** E158); the Qdrant folder filter is built from UUIDs that Pydantic has parsed (`ai-service/app/core/chat_models.py`, `ai-service/app/adapters/vectorstore/qdrant_store.py`; **[R]**); an id taken from the address bar is checked as a GUID before it goes into an API path (ADR-013) | None known | Info |

### 5.3 Key and secret leakage (KS)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| KS-1 | A secret is committed to git | developer | `.gitignore` excludes `.env`, `.env.*`, `*.pem`, `*.pfx`, `*.key`, `secrets.json`; only the two `.env.example` files are tracked and their secrets are empty; compose refuses to start with an empty secret; CI runs gitleaks over the full history (`.github/workflows/ci.yml`, `.gitleaks.toml`). `git ls-files` and `git log --all` were searched for env, pem, pfx and secrets files: none. Gitleaks itself has **never run** (no CI run, and it could not run locally, PROGRESS.md) **[N]** | A Gemini key was pasted into chat earlier and the owner has not recorded rotating it (PROGRESS.md, M5 and M6 close-out, open owner decision) | Medium until rotated |
| KS-2 | The Gemini key or the internal key reaches a component that does not need it | compromised worker or API | `WorkerSettings` has no field for either; the worker has no `env_file`; the API receives neither the Gemini nor the Qdrant key; only the AI service reads its `.env`; the context-token key is held by the API only (`scripts/check-compose.py`, E50, a script that CI runs against `docker compose config`; passed 53 of 53 at the M6 merge). The PDF child gets a nearly empty environment (**[T]** E113) | The child runs as the worker's user, so on Linux it could read the worker's own environment (broker login, Qdrant key) through `/proc` (ADR-008 point 9). A compromised AI service holds the Gemini key and has outbound internet | Medium |
| KS-3 | Keys, tokens or passwords in logs, error bodies, prompts, audit rows or events | any bug | .NET: start-up validators name the setting and never the value (**[T]** E99); logs never hold a password, e-mail, token or refresh cookie (**[T]** E98); tool calls leave neither key nor token in a response, log or audit row (**[T]** E34); audit rows hold no secret (**[T]** E84); the request sent to the AI service holds no secret, e-mail or access token; the context token is the one token it carries, by design (**[T]** E133). Python: `Settings` hides input in validation errors (`hide_input_in_errors`, `ai-service/app/config.py`; **[R]**); the executor never logs or reprs the key or token (**[T]** E47); the Gemini adapter logs the exception type only (`ai-service/app/adapters/llm/gemini.py`; **[R]**); the 422 handler returns field names and codes, never the input (`ai-service/app/main.py`; **[T]** E143); no prompt template has a place for a key or token: the prompts take only the user's name, role, department, language and memories (**[R]**) | Compose passes secrets as environment variables, readable by anyone with Docker access; the `Seed__*Password` values stay in the API container for its life (R8) | Low |
| KS-4 | Secrets in CI, images or compose | attacker with a fork or a PR | CI uses throw-away random secrets generated in the job, `permissions: contents: read`, `persist-credentials: false`, only `pull_request` and push to `main` (never `pull_request_target`), only the three demo passwords reach the browser tests and they are masked, Playwright traces are off (`.github/workflows/ci.yml`; **[R]**); `ai-service/.dockerignore` excludes `.env`, and the Dockerfile copies only `ai-service/app/`. **None of this has run in CI** **[N]** | Actions in `ci.yml` and images are pinned by tag, not SHA or digest (SC-3). The nightly evaluation job, which does hold `GEMINI_API_KEY`, is a separate secret surface (SC-6) **[N]** | Low |
| KS-5 | The JWT signing key leaks, so tokens can be forged | compromised API | The key is at least 32 bytes and not a placeholder or low-entropy, or the host refuses to start (**[T]** E99); only HS256 is accepted, `alg: none` and other algorithms are rejected (**[T]** E93); a forged token also needs the target's current security-stamp fingerprint, which is not in the signing key (**[T]** E95). Context tokens use another key and audience (**[T]** E24) | No key rotation or second key (`kid`) exists; after a leak every user must be signed out by changing the key | Low |
| KS-6 | The internal API key is guessed or leaks | anonymous; holder of the key | At least 32 characters, compared in constant time on both sides (`backend/src/DocuMind.Api/Tools/ToolContextAuthentication.cs`; `ai-service/app/api/security.py`; **[T]** E28, E129, E130); the AI service is default-deny (**[T]** E129); the key is refused if short (**[T]** E144). The same secret authenticates both directions (ADR-019 point 7) | Whoever holds it can read any folder through the AI service (actor table). No rate limit by address on `/internal` | Medium |
| KS-7 | The Qdrant key leaks, or one component misuses its write access | compromised AI service or worker | Qdrant requires a key, with CORS and telemetry off (`scripts/check-compose.py`; the M4 Docker run saw Qdrant refuse a call without its key, and the CI smoke test that repeats it has never run **[R]**). Only the AI service and the worker hold it | One shared, read-write key. The AI service only searches, so a read-only key would shrink the blast radius; Qdrant's read-only permission was never verified (PROGRESS.md, M3) | Medium |
| KS-8 | The SQL login is stolen, or used to alter the audit log | compromised API | The API connects as `documind_app`, never `sa` (`docker/sqlserver/init.sql`; `scripts/check-compose.py`). The `sa` password is not in the API's environment | `documind_app` is `db_owner` (it migrates at start-up), so a compromised API can edit or erase audit rows at SQL level; the audit table is not append-only (PROGRESS.md, M1) | Medium |

### 5.4 PII (PII)

Masking is defence in depth, not a guarantee (ADR-018). The four recognisers are e-mail, phone, Aadhaar (checksum) and PAN.

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| PII-1 | PII from a document appears in an answer | any user | Presidio masks Aadhaar, PAN, e-mail and phone in answers after the output filter, on by default (`PII_MASK_ANSWERS`), with a stream masker that gives the same result however the text is cut (`ai-service/app/core/pii.py`, `ai-service/app/adapters/pii/presidio_detector.py`; **[T]** E77); masking does not break citations (**[T]** E142); the scan is linear in the text length (**[T]** E82) | Not found: Aadhaar as 6+6 digits, numbers with a wrong checksum, a PAN whose fourth letter is not a valid holder type (`ABCDE1234F` was run through the masker in a throw-away probe: not masked), a mobile number written `98765 43210 98765 43210`, names, addresses, cards, accounts (ADR-018 known gaps). With `PII_MASK_ANSWERS=false` nothing is masked | Medium |
| PII-2 | PII typed in a question | the user | Flagged (`input_pii_detected`), never masked and never logged, so a lookup by PAN still works (ADR-018 point 6). The question is stored as typed in `ChatMessages`, readable by its owner, and is sent to Gemini and, for fallback, Ollama | A question's PII reaches Google, which may use free-tier prompts (GF-1). Nothing stops the user typing it | Medium |
| PII-3 | PII in logs | any bug | AI service: a logging filter masks the message and exception text of every record and withholds the line if the detector fails (`ai-service/app/logging_config.py`; **[T]** E75, E76). .NET: no question or answer text is logged (**[T]** E78, E98). The worker logs ids and error codes only (**[R]**, `ai-service/app/services/ingestion_service.py`) | The worker has no PII log filter; a change that makes it log text must add one first (ADR-018 point 7) | Low |
| PII-4 | PII in the audit log | Admin reader | The audit row holds ids, counts, flags and timings only; PII reaches it as the flags `input_pii_detected` and `answer_pii_masked` (ADR-012, ADR-018 point 10; **[T]** E78, E83, E84); e-mails are masked (`backend/src/DocuMind.Domain/Common/PiiMask.cs`); file names are never written to audit or logs (ADR-008 point 6; **[T]** E145) | This departs from the wording of spec component 19 and the owner has not confirmed it. The file name stays in Qdrant, broker queues and the outbox (7 days) while a document exists | Info |
| PII-5 | PII stored in memories | the user | Refused by the AI service and again by a .NET backstop with a shared sample list; cards, runs of ten digits and "password is ..." statements are refused too (ADR-018 point 8; **[T]** E79, E80, E81) | Names and addresses are not detected | Low |
| PII-6 | PII in what Gemini receives | operator | The user's display name, role and department are in every system prompt; file names and folder names appear in tool results and prompts (`ai-service/app/core/prompt_builder.py`; **[R]**). Public data only (S2) | Display names are real names; once sent they are with Google. File names can carry personal data (ADR-008's own example) | Low |
| PII-7 | Stored chats keep PII for ever | operator | Chats are owner-only and deleted with the chat (**[T]** E11); the audit log has a retention setting (`Audit:RetentionDays`, default 0 means keep) | No automatic deletion of chats or messages | Low |

### 5.5 Authentication and session (AU)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| AU-1 | Password guessing | anonymous | Lock-out after 5 failures for 15 minutes, counted atomically; at most five guesses are answered per lock cycle however many requests arrive (ADR-002 point 5; **[T]** E85, E87); a locked account answers like a wrong password (**[T]** E86); login 10 per minute per client address, refresh 30 (**[T]** E96); passwords need 12+ characters with upper, lower and a digit (`backend/src/DocuMind.Infrastructure/Identity/IdentityPolicy.cs`; **[R]**) | Anyone who knows an e-mail can keep password sign-in locked for it with five requests per 15 minutes; the demo accounts have public e-mails. The login gate is per process. Break-glass is a SQL statement (ADR-002) | Medium |
| AU-2 | Account enumeration by response or timing | anonymous | Unknown e-mail, wrong password and locked account return the same 401 (**[T]** E86, E146); a dummy hash is burned; `LoginTimingTests` guards the spread (**[T]** E147) | About 10 to 16 ms idle, 100 to 250 ms under CPU contention, between an existing and an unknown account (ADR-002) | Low |
| AU-3 | Access token theft | XSS; local malware | The token lives in memory only, never in storage or a cookie (ADR-013; **[T]** E140, E73); 15 minutes; `connect-src 'self'` and `script-src 'self'` (**[T]** E71) | Logout does not end an access token already issued, up to 15 minutes (**[T]** E92) | Low |
| AU-4 | Refresh token theft or replay | attacker with the cookie | 256-bit random value stored as SHA-256 hash; HttpOnly, Secure, SameSite=Strict, path `/api/auth` (**[T]** E89); rotation with reuse detection that revokes the whole family (**[T]** E88); parallel use cannot succeed twice (**[T]** E91); absolute 30-day cap (ADR-002 point 3); Origin check on refresh and logout (**[T]** E90) | A stolen token used first lives until the cap. The Admin has no revoke-sessions lever; a role change is the only workaround (R1) | Medium |
| AU-5 | Forged or tampered JWT, algorithm confusion | anonymous | Issuer, audience, lifetime and the single algorithm HS256 are pinned (**[T]** E93, E149) | None known | Info |
| AU-6 | CSRF and cross-origin calls | malicious site | Bearer header, not an ambient credential; refresh and logout are cookie-based and protected by SameSite=Strict plus the Origin check (**[T]** E90); strict CORS for the one Angular origin (**[T]** E100); `frame-ancestors 'none'` (**[T]** E71, E101) | Safari treats `localhost` cookies differently (ADR-004); not tested | Info |
| AU-7 | One user's session or chat bleeds into the next user's in the same tab | local user | The access token has an epoch; stale refreshes and requests from an older epoch are neither applied nor replayed; the chat store dies with the session (ADR-013; **[T]** E148 and the Playwright test E73, last run against Docker and nginx in M5) | A discarded answer's `Set-Cookie` is still applied by the browser (ADR-013); sign-out is not broadcast to other tabs | Low |
| AU-8 | Role escalation by a crafted body | Admin API user, anonymous | Enums are strict: numbers and lists such as `"Viewer, Manager"` are refused (ADR-009 point 6; **[T]** E102); the last Admin cannot be demoted (serializable transaction, ADR-006 point 4); role changes rotate the stamp (**[T]** E94) | None known | Info |
| AU-9 | No credential lifecycle | everyone | Passwords can be set only by the Admin at creation or by the seeder; there is no change, reset, unlock, deactivate or revoke-sessions endpoint (code: `AuthController`, `AdminUsersController`) | See R1 and R8 | High |

### 5.6 Upload and ingestion (UP)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| UP-1 | A malicious PDF attacks the parser or exhausts the worker | malicious document author | PDF-only: the extension and the first five bytes `%PDF-` are both required (**[T]** E105, E115); 20 MB counted while streaming (**[T]** E107); 500 pages and 5,000,000 characters; parsing runs in a child process that is killed after 60 seconds and capped at 2 GiB on Linux (`ai-service/app/adapters/extraction/sandboxed.py`; **[T]** E112, E113). The worker runs as a non-root user with all capabilities dropped, read-only files and no inbound port (`scripts/check-compose.py`) | The child is a resource limit, not a security boundary: same user, same container (ADR-008 point 9). One worker handles one message at a time, so a writer can hold it for up to 60 seconds per upload. The 2 GiB cap, file modes and the symlink test were never run on a real Linux kernel **[N]** (PROGRESS.md, M2) | Medium |
| UP-2 | Oversized or slow uploads exhaust disk, connections or memory | any writer; anonymous at nginx | 3 uploads in flight per user and 16 in all (**[T]** E108); 20 a minute per user (**[T]** E161); bodies are capped in the API and read to a temporary file (**[T]** E107); malformed multipart bodies are 400, 408 or 413, not 500 (`backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs`); nginx adds `limit_conn`, `limit_req` and a body timeout, pinned by text tests (**[T]** E141) | The nginx limits' behaviour (429 under a flood, the 22 MB cap, the body timeout) was never exercised **[N]**. Six write-capable accounts can use up the global cap by talking to the API directly. **There is no storage quota:** a Manager with Write access can upload up to 20 files a minute at 20 MB each (about 400 MB a minute) onto a host disk shared with SQL Server and Qdrant; deleting frees it, but nothing caps or alerts (R29) | Low |
| UP-3 | Path traversal through the file name or the message | malicious document author; broker login holder | Storage names are `{folderId}/{random guid}.pdf`; the original name is only a label, last path part, control and right-to-left characters removed (**[T]** E106, E109, E114); the worker refuses absolute paths, `..`, backslashes, over-long paths and symlinks that leave the root (`ai-service/app/core/paths.py`; **[T]** E110) | The symlink case is covered by a test that needs Linux **[N]** on this machine | Low |
| UP-4 | A swapped or corrupted file is indexed | broker login holder | The worker compares the SHA-256 in the message with the file it reads (**[T]** E111) | A forged message cannot change the file but can re-scope it (PL-2) | Low |
| UP-5 | Hidden text in a PDF reaches the model | malicious document author | Unicode tag characters are decoded for the scan, flagged `hidden_text` and removed from stored text (**[T]** E61); other invisible characters are stripped at prompt time (**[T]** E54) | Invisible characters other than the tag block stay in stored text and file names; they are removed when a prompt is built | Low |
| UP-6 | A poison message loops or a document stays "Processing" | any writer | Three attempts with our own counter, then the dead-letter queue (ADR-007; **[T]** E128); a sweeper fails documents stuck for 30 minutes (**[T]** E150) | A real broker's behaviour is **[N]** since M5 (Docker cannot start) | Low |
| UP-7 | A deleted document stays searchable | Manager | The worker removes the points on `document.deleted`; the citation gate blocks a cited document that no longer exists (**[T]** E151) | Delete is retried for about 6 seconds, then dead-lettered; two workers can race an upload and a delete; there is no reconciliation job (ADR-007). Orphan chunks can enter a prompt even though a citation of them is blocked | Low |

### 5.7 Output handling (OH)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| OH-1 | Data leaves through an image, a link or HTML in the answer | malicious document author | The output filter removes markdown images, links with a target, `http://`, `https://`, `ftp://` and `www.` addresses, the link and reference-definition forms of `//host`, and HTML tags, and gives the same result however the stream is cut (`ai-service/app/core/output_filter.py`; **[T]** E64, E65, E68; fuzzed against a CommonMark parser). The renderer uses DOMPurify with an allow-list that has no `img`, keeps only `http(s)` links with `rel="noopener noreferrer"`, and takes `[n]` markers out of the shown text only for sources the server sent, leaving a space where removing one would join words and leaving a marker between two groups of digits visible, read from the whole block of the answer and not from one text node (`frontend/src/app/shared/markdown/answer-html.ts`, ADR-023; **[T]** E70, E72). The CSP allows `img-src 'self' data:` and `connect-src 'self'` (**[T]** E71). A throw-away probe (outside the repository, not a test) ran the filter and the `marked` parser used by the frontend (version 18.2.1 in `frontend/node_modules`) on sample strings: `www.` and scheme forms are removed, `[x](//host)` is broken, a standalone `//evil.com` in prose passes unchanged (inert: neither CommonMark nor `marked` links it), `evil.com/c?d=secret` passes as text and `marked` does not turn a bare domain into a link **[R]**. The fuzz test uses a CommonMark parser as its oracle while the browser renders with `marked`, so a difference between the two parsers is not ruled out (R27) | A hostile document can still make the answer print the user's question inside a bare domain or an obfuscated address as plain text, which the user would have to copy by hand. Not run end to end with a real model **[N]** | Low |
| OH-2 | Script or markup execution in the browser (model text, file names, chat titles, user names) | malicious document author or user | Answers are rendered into a `DocumentFragment` through DOMPurify; nothing assigns `innerHTML`, `outerHTML`, `srcdoc` and similar, and Angular's `bypassSecurityTrust*` is banned by a source scan (**[T]** E139); everything else from the server is interpolated and escaped; an answer over 8,000 characters or a parser overflow is shown as inert plain text (**[T]** E138); CSP `script-src 'self'` is pinned exactly by a test (**[T]** E71); a hostile answer in a real Chromium (**[T]** E72) | The CSP keeps `style-src 'unsafe-inline'` (Angular component styles). Pathological markdown costs about 0.6 s of the viewer's own tab (PROGRESS.md, M4) | Low |
| OH-3 | E-mail addresses, `mailto:` text and bare domains pass the output filter | malicious document author | The filter does not remove them (ADR-011). The Presidio masker, which runs after the filter and is on by default, masks e-mail addresses, including inside `mailto:` text (verified with a throw-away probe on `bob@evil.com` and `mailto:bob@evil.com?subject=abc`); the renderer drops non-`http(s)` links (**[T]** E137) | With `PII_MASK_ANSWERS=false` e-mail text passes. Bare domains (`evil.com/x`), and obfuscations such as `bob at evil dot com`, pass in all configurations. The masker reads the markdown source, the reader sees the rendered text: markdown emphasis inside a value (`98**765**43210`, `bob@evil.**com**`) is one value only after rendering and is not masked (found by the round 3 review of ADR-023; true with or without a citation marker) | Low |
| OH-4 | A forged citation makes a false answer look sourced | malicious document author | `n` numbers retrieved chunks; an unknown `[n]` is removed (`ai-service/app/core/citations.py`; **[T]** E64); the relay forwards only plain model, intent and template labels and fixed error text (**[T]** E136); the renderer hides only the markers of server-sent sources and lists only the server's own sources (**[T]** E70) | Since ADR-023 the reader sees which sources an answer used, not which sentence each supports (the owner chose this); while an answer streams, and after Stop, every marker is hidden and there is no list yet; a `[n]` left visible (in code, in link text, between digit groups, or one the server did not send) keeps the model's own number, which is not a list number. The rule that stops a removed marker from joining what the server checked apart (words, a URL, an address, a number) is a bounded heuristic, not a proof (ADR-023); it errs toward leaving a marker visible. A valid citation next to a false statement cannot be detected. Faithfulness is a model-judged metric of the M7 evaluation (1.00 over the answers the judge scored, in two runs on a 29-case fictional corpus, ADR-021); it cannot see a false statement that the cited chunk happens to support **[N]** | Medium |
| OH-5 | Text streamed before a block is shown | any | An `error` after tokens means "discard what was streamed"; the stored message is the fixed fallback (ADR-011 point 3; **[T]** E152). Streamed text is already filtered and settled | The user briefly sees filtered text that is later discarded | Info |

### 5.8 Availability and abuse (AV)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| AV-1 | Request flooding | anonymous; signed-in user | Login and refresh are limited per client address (**[T]** E96); chat 20 messages a minute and 2 answers at once per user (**[T]** E116); uploads as in UP-2; 2,000-character questions (**[T]** E134); 64 KB bodies (**[T]** E132); 500 chats per user (**[T]** E117). The AI service refuses any call without the key before reading a body (**[T]** E129) | Every other authenticated endpoint (folders, document list, delete and reprocess, admin users, audit) has no per-user limit. Limits are per process and keyed on the client address, which behind a terminator needs `real_ip` (ADR-004; **[T]** E97 for the trusted-proxy rule) | Medium |
| AV-2 | The free Gemini quota is exhausted | any user | Per-user chat limits (above). A circuit breaker per model stops waiting on a failing model after five failures and answers from Ollama (ADR-020; **[T]** E118, E119) | One user can burn the shared quota; the breaker is shared by all users and per process; there is no global budget. The free-tier daily quota ran out on three models during M5 (PROGRESS.md) | Medium |
| AV-3 | A stalled or hostile stream holds the API | faulty or compromised AI service | The relay bounds silence (5 minutes), bytes (1 MiB), events (10,000) and total time (10 minutes) and caps the answer at 20,000 characters (ADR-010; **[T]** E120, E121, E122) | The AI service has no global concurrency cap or queue; embedding runs on its CPU **[N]**: not measured with many users | Low |
| AV-4 | The SQL connection pool is drained | signed-in user | Session checks are cancellable and caught inside the bearer event (ADR-002; **[T]** E123, E154) | Open (R6): about 800 aborted authenticated reads per second against one locked row drained the pool of 100 on LocalDB; it needs a signed-in client and a stalled row, the database with read-committed snapshot off (the compose default), and was **not re-checked on a TCP SQL Server** | Medium |
| AV-5 | Aborted heavy admin reads stall | Admin | None beyond the above | `/api/admin/users` and `/api/admin/audit` list reads sometimes ran about 25 s on LocalDB after an abort (PROGRESS.md, M1); admin only | Low |
| AV-6 | The audit table grows | anonymous; key holder | Failed logins are written at the login rate limit; a refresh with an unissued token writes nothing (**[T]** E153); retention is configurable | Retention is off by default (`Audit:RetentionDays` 0) | Low |
| AV-7 | A writer blocks ingestion for everyone | Manager | Per-upload limits (UP-1, UP-2); the sweeper (UP-6); Reprocess works | Honest documents queued behind hostile ones can be failed as `Ingestion.TimedOut` | Low |
| AV-8 | A scan or masker is slowed by hostile text | any user, document author | Every injection rule is a bounded pattern (**[T]** E125); the PII scan is windowed and linear (**[T]** E82) | The PII scan runs on the event loop (worst measured 0.17 s on 2,000 characters) | Low |

### 5.9 Supply chain (SC)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| SC-1 | A banned or non-free dependency enters | developer | The banned list is in `CLAUDE.md` and `docs/dependencies.md`. `scripts/check-dependencies.py` checks `docs/dependencies.md` against the NuGet, npm and Python manifests and lock files and scans them, and the hash-pinned DeepEval file, for LangChain, LlamaIndex, PyMuPDF, MediatR 13+, AutoMapper 15+, FluentAssertions 8+ and MassTransit 9+ (**[T]** `ai-service/tests/unit/test_release_scripts.py`; the `ai-service` job in `ci.yml` runs it). It reported nothing on 2026-11-30 | No CI step reads licences: a licence is checked by hand when a row is added. The script has never run in CI **[N]** | Low |
| SC-2 | A dependency has a known vulnerability | upstream | CI runs `dotnet list package --vulnerable`, `pip-audit` and `npm audit` (`.github/workflows/ci.yml`); Dependabot is weekly for Actions, Docker, Compose, NuGet, npm and uv (`.github/dependabot.yml`). `npm audit` and `pip-audit` passed at the thresholds when run locally in M1 and M2 (PROGRESS.md) **[R]** | **CI has never run.** `npm audit --audit-level=high` exits 1 for a build-tooling advisory with no fix (picomatch); the step is non-blocking by the owner's decision, and moderate advisories remain in the lint toolchain | Low |
| SC-3 | A compromised GitHub Action, image or tag | upstream | Workflow permissions are `contents: read` and credentials are not persisted (**[R]**); the actions of the evaluation workflow, which holds the Gemini key, are pinned to commit SHAs (SC-6; **[T]** `tests/eval_suite/test_sweep_report_judge_cli.py`) | The actions of `ci.yml` are pinned by tag (`actions/checkout@v7`), not by SHA; base images and the gitleaks image by tag, not digest (PROGRESS.md, M1). `ci.yml` holds only throw-away secrets, so a moved tag there costs less than in `eval.yml` | Medium |
| SC-4 | The embedding model is replaced or poisoned | compromised worker; Hugging Face | The model is downloaded by the worker without a pinned revision (PROGRESS.md, M2) **[N]**; the AI service sets `HF_HUB_OFFLINE` and mounts the volume read-only. **The worker's own mount is read-write** (R4) | A replaced model changes retrieval; whether a replaced file can run code depends on the loader and file format **[N]** | Medium |
| SC-5 | Telemetry or a heavy dependency tree in the evaluation | developer | DeepEval is not in `uv.lock`, `pyproject.toml` or any image; it is installed only for an evaluation, from `ai-service/eval/requirements-deepeval.txt` (hash-pinned, `uv pip install --require-hashes --no-deps`). Its telemetry is switched off (`DEEPEVAL_TELEMETRY_OPT_OUT`), its `.env` autoload is off (`DEEPEVAL_DISABLE_DOTENV`) and its pytest plugin is disabled (`-p no:deepeval` in `pyproject.toml`); it is imported lazily inside `eval/judge.py` (ADR-021; **[T]** `tests/eval_suite`, `tests/unit/test_release_scripts.py`) | The file is refreshed by hand; `ci.yml` runs `pip-audit --require-hashes` on it, which is the only automated watch (Dependabot does not read it) | Low |
| SC-6 | The nightly evaluation job is the one place where a secret meets the Gemini key and a model download | anyone who can dispatch a workflow or change what it runs; a poisoned dependency or model | `.github/workflows/eval.yml` runs only on a schedule and by manual dispatch, never on a pull request; `permissions: contents: read`; `persist-credentials: false`; Actions pinned to commit SHAs (resolved with `git ls-remote` against the release tags); the secret reaches only the two steps that use it; the dispatch inputs reach the shell through environment variables and a numeric check; the report holds no prompts, no retrieved text and 300-character answer excerpts (`ai-service/eval/report.py`; **[T]** `tests/eval_suite/test_sweep_report_judge_cli.py`); it skips cleanly when the secret is absent | The job names `environment: evaluation`, but the protection lives in GitHub's settings and was never configured: until the key is an environment secret restricted to `main` (and the repository-level copy is deleted), a workflow pushed on any branch by anyone with write access can read it (R28). The `intfloat/multilingual-e5-small` revision is not pinned. The DeepEval file is hash-pinned but refreshed by hand and installed in the same job that holds the key. Report artifacts hold answer excerpts, which come from public documents by policy (S2). The workflow has **never run** **[N]** | Medium |
| SC-7 | An asset of unclear licence is published | owner | `docs/dependencies.md` lists it | The orb shader's author and licence were never verified (PROGRESS.md, M4b) | Info |

### 5.10 The internal tool door (IT)

`POST /internal/tools/{name}` lets the AI service call back into .NET. It is the only route where the permission-owning service
acts on arguments chosen by a model (ADR-019).

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| IT-1 | An unauthenticated or forged call | anonymous | Its own authentication scheme: the internal key, compared in constant time on hashes, then a context token (own key, audience `documind-tools`, HS256 only, no clock skew, at most 120 s, issued and validated, at most 2,048 characters), then the user must exist, not be locked, and own the chat. Every failure is the same plain 401 (`backend/src/DocuMind.Api/Tools/ToolContextAuthentication.cs`, `backend/src/DocuMind.Infrastructure/Tools/ContextTokenService.cs`; **[T]** E24, E25, E26, E28, E30). A user access token is not accepted there (**[T]** E29) and a context token opens no other endpoint (**[T]** E155). The tool controller accepts only the tool scheme and is never anonymous (**[T]** E42) | No address rate limit and no lock-out on key guessing; a 32-character secret makes that infeasible, and the failure is silent (R15) | Low |
| IT-2 | A token is replayed or used more than the loop needs | holder of a token (the AI service) | Bound to user and chat; one `jti` per token and at most 5 calls per token, the refused ones counted (`backend/src/DocuMind.Application/Tools/InMemoryToolCallLimiter.cs`; **[T]** E32); expiry (**[T]** E25) | The counter is per process; the AI service itself sees the token and its limit is 3 calls per turn, so the 5 is a backstop | Low |
| IT-3 | Privilege escalation to `get_audit_stats` | Viewer, Manager | The role comes from the database on every call, never from the token (**[T]** E31); the catalog gate, a `[RequiresRole(Admin)]` on the use case, and the AI service offering only `allowedTools` (**[T]** E36, E44, E157); an unknown tool and a tool outside the role give the same 403 (**[T]** E156) | None known | Info |
| IT-4 | Reading outside the caller's folders through arguments | compromised AI service | See PL-4 (**[T]** E19, E20); the argument names are strict and unknown or repeated keys are 422; a search is a `CHARINDEX`, not a `LIKE` (**[T]** E158) | None known | Info |
| IT-5 | The door is reachable from outside the intended path | local user; compromised container | nginx proxies only `/api/` and sends everything else to the single-page app (`frontend/nginx.conf`; **[T]** E41, `scripts/check-compose.py`). **Not reachable through nginx** in the stack as written: the behaviour over HTTP was not run since M5 **[N]**. The route is hidden from the OpenAPI file (**[T]** E43) | `/internal` is reachable on the API's own published port `127.0.0.1:5080` and from the `ai` network. It still needs the key and a valid token (ADR-019 accepted findings). A second, internal-only listener is not built | Low |
| IT-6 | Calls hide from the audit log, or the log is flooded | compromised AI service; key holder with a token | One audit row per call, written in .NET, including refused, timed-out and aborted calls (`backend/src/DocuMind.Application/Tools/ExecuteToolCommandHandler.cs`; **[T]** E38); arguments are recorded as their shape: strings as their length only (**[T]** E35; ADR-019 point 6, owner confirmation open) | After the per-token cap each refused call still writes a row (key and valid token needed, 2 minutes). A 401 produces only the generic request log line (path and status), with no reason and no counter **[R]** (R15) | Low |
| IT-7 | A slow or hung tool holds resources | compromised AI service | 4 KB body (**[T]** E33); 8 s tool limit with a 504 and exactly one failed audit row, also when the tool ignores cancellation and when the caller drops the connection (**[T]** E38); results are capped at 50 folders, 10 files, 10 flags and 200-character strings | A tool that ignores cancellation for more than 2 s can still lose its audit row (the 504 stands; PROGRESS.md, M6) | Low |
| IT-8 | A tool writes data | model, attacker | There is no write tool; a tool handler is built only from the caller, the clock and read-only contracts (**[T]** E39); only the execute handler touches the database, and it writes the audit row only (**[T]** E160) | None known | Info |
| IT-9 | The model's tool choice steers the AI service's outgoing call (another URL, another host, injected headers) | model; malicious document author | The URL path comes from a fixed table keyed by tool name, and a name that is not in the table makes no request; arguments travel only in the JSON body; the headers are fixed; redirects are never followed; the answer is read with a 64 KB limit and a 10 s ceiling (`ai-service/app/adapters/tools/http_executor.py`; **[T]** E163, E164) | None known | Info |

### 5.11 The Gemini free tier (GF)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| GF-1 | Google may use free-tier prompts to improve its products, so anything in a prompt may leave the organisation for good | any user, operator | **Policy only**: public documents only (spec 2 and 7, `README.md`). Technically, each turn can send the question, up to six replayed messages and the summary, memories, the user's name, role and department, the top chunks with file names, tool results and audit aggregates (`ai-service/app/core/prompt_builder.py`; **[R]**). Nothing classifies a folder as public or checks an upload; any Manager can upload anything. Ollama is the local fallback | A control that depends on every uploader following a rule. Irreversible once sent | High if non-public data is ever uploaded |
| GF-2 | A model reply is hostile, unsafe or malformed | the model | Replies pass the output filter, canary check and PII masker (PI-2, OH-1); with both models down the turn ends in a typed error, not a crash (**[T]** E124); a safety block becomes a polite refusal (`ai-service/app/services/chat_orchestrator.py`, `_answer`; **[R]**); structured replies are schema-validated with a default on failure (ADR-017) | | Low |
| GF-4 | The fallback sends the same prompts to Ollama | operator | Local container on the `llm` network only, profile `local-llm` (`scripts/check-compose.py`) | Ollama is also published on `127.0.0.1:11434` without authentication, and holds no document data of its own | Low |

### 5.12 Network and deployment (NW)

| ID | Threat | Who | Mitigation, with proof | Residual risk | Severity |
|---|---|---|---|---|---|
| NW-1 | Traffic is read or altered on the wire | network attacker | Loopback only (S1); one Docker network per pair that must talk, so the AI service is reachable only from the API and its backends (`scripts/check-compose.py`, E50); a TLS terminator is required beyond `localhost` (ADR-004, S3) | Every internal hop is plain HTTP or AMQP, the SQL link trusts any certificate, and nginx serves HTTP. A deployment without a terminator sends tokens in clear text | Medium |
| NW-2 | The client address is wrong, so rate limits share one bucket | operator | The API trusts `X-Forwarded-For` only from nginx's fixed address (**[T]** E97); nginx overwrites the header; IPv6 clients are grouped by /64 | Behind a terminator `set_real_ip_from` must be configured (shown commented in `frontend/nginx.conf`); otherwise one abuser can lock everyone out of login. Not verifiable without a deployment topology | Medium |
| NW-3 | Developer ports are reachable from the host | local user | Every published port binds to `127.0.0.1` (`scripts/check-compose.py`); SQL Server, RabbitMQ (and its management UI), Qdrant and Ollama each need their own secret, except Ollama | Anyone on the host can try them; the `sa` password and the broker administrator login guard the first two | Low |
| NW-4 | A container is more privileged than it needs | compromised container | Our containers drop all capabilities and set `no-new-privileges` (`scripts/check-compose.py`); the API and AI images end with a non-root `USER` and the frontend image is `nginxinc/nginx-unprivileged` (their Dockerfiles; the compose check only proves that no service sets `user: root`, not what an image runs as); no service runs privileged, mounts the Docker socket or uses host networking (`scripts/check-compose.py`) | SQL Server, RabbitMQ, Qdrant and Ollama are third-party images that do not take the `x-hardening` anchor, and Ollama runs as root by default. Root filesystems are not read-only and images are not digest-pinned (PROGRESS.md, M1): both need a Docker run to verify | Low |

## 6. Remaining risks

Ranked by severity and by how little stands in the way. The status column was checked against `PROGRESS.md` and the code on
2026-11-27, not copied from earlier text.

| Rank | Risk | True current status | Severity | What would close it |
|---|---|---|---|---|
| R1 | **No Admin password reset, unlock, deactivate or revoke-sessions, and no way for a user to change a password.** After a credential theft the only lever is a role change, which rotates the security stamp and ends that user's sessions. Seed and Admin-set passwords are permanent. There is no break-glass for a stolen Admin password, and the last-Admin rule stops the only Admin from being demoted. The demo accounts' e-mails are public, so anyone can lock them out (AU-1) | **Open, not built.** Checked in code: `AuthController` has login, refresh, logout and me; `AdminUsersController` has list, create and change role; no other controller changes a password, a lock or a session. `PROGRESS.md` (M1 and M4 notes) says "before M7"; `docs/plan/M7.md` (question 1) recommends a separate step after M7. Break-glass for a lock is one SQL statement (ADR-002), which unlocks and does nothing for a stolen password | High | New use cases, endpoints, audit events and Admin pages |
| R2 | **Public data only is a policy, not a control** (GF-1) | Open by design. README and spec 7 state the rule; nothing in the product enforces it | High if the rule is broken | A per-folder classification that blocks Gemini for non-public folders, or Ollama only |
| R3 | **One shared RabbitMQ login, administrative, held by the worker that parses hostile PDFs and by the API; messages are unsigned** (ADR-007) | Open. Confirmed in `docker-compose.yml`: one `RABBITMQ_DEFAULT_USER`/`PASS` for the API and the worker. The M7 plan recommends accepting it | Medium | Per-service broker users from a definitions file; a signed upload message |
| R4 | **A compromised worker or AI service has a wide reach; the `models` volume is writable by the worker.** The worker can replace the model files the AI service loads. ADR-008 point 10 and the comment in `docker-compose.yml` say the AI service's read-only mount prevents this; it protects the AI service from writing, not from reading what the worker wrote. Both share one read-write Qdrant key; the PDF child is not a boundary | **Open. Found while the threat model was written (M7); an owner decision.** `docker-compose.yml`: the `ai-worker` service mounts `models:/models` without `read_only`; `scripts/check-compose.py` asserts only that the AI service's mount is read-only. Whether a replaced model can execute code depends on the loader and file format: not verified | Medium | Mount the worker's `models` volume read-only after the first download (or pin the model into the image), a read-only Qdrant key for the AI service, one container per parse |
| R5 | **Prompt-injection resistance of the real model is only sampled** (PI-2) | Open. Structural defences are tested. Two real evaluation runs (2026-11-30) included 2 document-planted injection cases, 1 user-typed image request and 1 rules-reveal request (refused at the intent step in run 1; answered "not found" by the model in run 2); the model followed no planted instruction. Leakage was 0 over 6 permission cases, which shows the folder filter and the harness, not the model's resistance (section 9, ADR-021) | Medium | More injection cases per category, more than one model, and a tracked threshold |
| R6 | **The M1 connection-pool exhaustion note** (AV-4) | **Still open.** The cancellable session check fixed bursts (300 abandoned reads) but not a sustained flood (about 800 a second against one locked row); no per-user limit exists on authenticated endpoints other than chat and upload; not re-checked on a TCP SQL Server (the M1 note asked for that in this threat model) | Medium | A concurrency cap or rate limit on authenticated endpoints; a re-test on a TCP SQL Server with RCSI off |
| R7 | **Stored chat history, summaries and citations stay readable to their owner after a folder grant is revoked** (PL-5) | Open by design (ADR-011, ADR-017) | Medium | Re-check history against current grants, or delete a user's chats on revocation |
| R8 | **Permanent `Seed__*Password` values in the API container, and demo accounts with public e-mails** (M1 note) | Open. `docker-compose.yml` requires all three; `DemoDataSeeder` never resets an existing password; there is no password change (R1) | Medium | Remove the variables after the first start, or seed once from a job; R1 |
| R9 | **The runtime SQL login is `db_owner`**, so a compromised API can alter the audit log | Open (M1 note) | Medium | Separate migration and runtime logins; an append-only audit table |
| R10 | **PII masking has gaps and a question's PII goes to Gemini unmasked** (PII-1, PII-2) | Open, documented (ADR-018) | Medium | NER-based detection; masking questions where a lookup does not need the value |
| R11 | **Rate limits depend on a correct client address, and the stack has no TLS** (NW-1, NW-2) | Open, operational (ADR-004) | Medium | A deployment guide, tested with a terminator |
| R12 | **Supply chain pins are weak.** Actions in `ci.yml` and images by tag (the actions in `eval.yml` are pinned by SHA), the embedding model without a revision | Open. Pushed to GitHub on 2026-12-03; CI then ran and failed (new npm advisories, gitleaks on fake test values, a Compose v5 output change, an `eval.yml` step before the checkout). Fixed on 2026-12-09 (and a `filelock` advisory the next run found); CI is green on `main` since `cc258d7` (2026-12-09), gitleaks and the npm and Python audits included. Dependabot is on | Medium | Pin Actions by SHA and images by digest, pin the model revision |
| R13 | **`summarize_document` reads the start of a long document and uses the folder list taken at the start of the turn** | Open, accepted (ADR-019). The "partial" note does not mention chunks dropped by the token budget | Low | Read per-chunk with a fresh folder list; mention budget drops |
| R14 | **Bare e-mail addresses, `mailto:` text and bare domains are not removed by the output filter** (OH-3) | Open, but narrower than earlier notes. Presidio masks e-mail addresses by default (verified with a probe); bare domains and obfuscated forms pass as text; a bare domain is not a link in the renderer (`marked` 18.2.1). `PII_MASK_ANSWERS=false` removes the e-mail mitigation. ADR-014 point 8 says `www.` text can pass the filter; the code removes it (`URL_PREFIXES` in `ai-service/app/core/output_filter.py`) | Low | Strip bare domains with a path or query; keep masking on |
| R15 | **A 401 on `/internal` is visible only as the generic request log line; refused calls after the per-token cap still write audit rows** | Open. Checked in code: the authentication handler logs nothing and returns one fixed failure; `ExecuteToolCommandHandler` writes a row for every refused call, key and valid token needed | Low | A counter or log with a reason code; stop writing after the cap |
| R16 | **`/internal` is reachable on the API's own published port** (IT-5) | Open, accepted (ADR-019). Needs the key and a token | Low | A second, internal-only listener |
| R17 | **The circuit breaker, the call counter, the login gate and the upload limits are per process** | Open, accepted for one instance (ADR-002, ADR-019, ADR-020). The breaker is also shared by all users | Low | Shared state (Redis or the database) before scaling out |
| R18 | **The context token lives 120 seconds and a refused call is a fail-closed 401** | Open, accepted. A slow local model can outlive the token in a long loop; the call is refused and the turn falls back to the document path (ADR-019) | Low | Re-issue on demand through .NET |
| R19 | **Session limits.** Logout does not end an access token (up to 15 minutes); a lock-out does not end a session; no cross-tab sign-out; a stolen refresh token lives to the 30-day cap; login timing differs by about 10 to 16 ms idle | Open, accepted (ADR-002, ADR-013) | Low | Part of R1; a token deny-list |
| R20 | **Deleted documents' chunks can stay searchable** if the delete retry fails or two workers race (UP-7) | Open (ADR-007). A citation of them is blocked | Low | A reconciliation job |
| R21 | **Injection-flagged documents stay searchable** (PI-2) | Open by design: the flag is advisory | Low | A quarantine state until an Admin reviews |
| R22 | **The citation gate is detective for streamed text** (PL-1) | Open, deferred (ADR-011): a `sources` event before the first token needs a contract change | Low | The pre-token `sources` event |
| R23 | **A leftover Write grant revives on re-promotion** (PL-8) | Open, accepted (ADR-003) | Low | A cleanup through the Folders contract |
| R24 | **No `Permissions-Policy` header from nginx; `style-src 'unsafe-inline'`; nginx does not set `server_tokens off`; the .NET AI client leaves `AllowAutoRedirect` on** | Open (PROGRESS.md, M4b). The API sets the header on its own responses; the last two are theoretical (the AI service is trusted) | Low | One `add_header` line and a test |
| R25 | **Refresh-token rows are never purged** (AU-4) | Open. Checked in code: no job or handler deletes expired or revoked `RefreshTokens` rows (only the audit log has a retention job); the table grows with every sign-in and refresh | Low | A retention job like the audit one |
| R26 | **Locking a victim's account also switches off their tools.** The tool door refuses a locked user while their chat continues, so five wrong passwords (the demo e-mails are public, R1) degrade that user's tool answers to the document path | Open. Reasoned from `ActiveUsers` and `ToolContextAuthentication`; not run | Low | Part of R1 |
| R27 | **The output filter's fuzz oracle is a CommonMark parser; the browser renders with `marked`.** A difference between the two could hide a link form the filter does not remove (OH-1) | Open. The renderer's own sanitiser and the CSP are the second layer (OH-2) | Low | The same fuzz corpus run through `marked` |
| R28 | **The evaluation workflow is a secret surface** (SC-6): the key is a repository secret that a workflow on any branch can read until it is moved into the `evaluation` environment, an unpinned model revision, a hash-pinned DeepEval file refreshed by hand and installed in the job that holds the key, and it has never run | Open, an owner action in GitHub's settings. Create the `evaluation` environment, restrict it to the `main` branch (required reviewers if wanted), put `GEMINI_API_KEY` and the two model variables on it, **delete the repository-level copies**, and use a dedicated Gemini key with a quota cap. Adding `environment:` to the workflow protects nothing by itself (GitHub creates an unprotected environment on first reference, and a job whose environment has no such secret falls back to the repository secret, which is why deleting the repository copy is the real control; not verified in GitHub). Pin the model revision before relying on the nightly run | Medium | The protected environment, a dedicated capped key, a pinned revision |
| R29 | **No storage quota for uploads** (UP-2) | Open. Up to about 400 MB a minute per write-capable account until the host disk is full; deleting frees it | Low | A per-folder or total byte cap and an alert |
| R30 | **The AI service's HTTP clients honoured proxy environment variables.** If an operator sets `HTTP_PROXY` or `HTTPS_PROXY` for Gemini egress, a client with httpx's default `trust_env=true` sends its traffic through that proxy unless `NO_PROXY` lists the target. The Qdrant client did so twice: its REST client, and a start-up version check that runs in a thread with its own `httpx.get` and sends the `api-key` header (reproduced by the security reviewer with a loopback fake proxy; checked in the installed library) | **Fixed in M7 for the three clients that carry an internal secret:** the tool executor (internal key and context token to `http://api:8080`), the Ollama client and the Qdrant client (Qdrant key, built through `create_qdrant_client` in the worker and the AI service, which also switches the version check off with `check_compatibility=False`) now set `trust_env=False` (**[T]** `tests/unit/test_tool_executor_http.py`, `tests/unit/test_ollama_client.py`, `tests/unit/test_qdrant_store.py`, including a test that a fake loopback proxy receives no connection, `tests/unit/test_chat_composition.py`). A side effect: `trust_env=False` also ignores `SSL_CERT_FILE` and `SSL_CERT_DIR`, so an `https://` Qdrant with a private CA fails TLS verification (it fails closed; the key stays in its header). The Gemini client keeps proxy support on purpose. The .NET `HttpClient` to the AI service was not checked | Low | Check the .NET client's handler |
| R31 | **nginx resolves `api` once, and `api`, `frontend` and `ai-worker` have no healthcheck** | Open. `proxy_pass http://api:8080;` is a literal host name, which nginx resolves when it loads the file; if the API container is re-created with another address, `/api/` answers 502 until nginx is restarted. `depends_on` cannot wait for services that have no healthcheck. Reasoned from nginx's documentation; not run | Low | A `resolver` with a variable in `proxy_pass`, and healthchecks |
| R32 | **Start-up guards on secrets are uneven.** `AiService:InternalApiKey` is checked for length only and may equal `Jwt:SigningKey` (the AI service holds the internal key, so reusing one value hands it the signing key; it still cannot forge a token without the user's stamp fingerprint, KS-5); the internal, Qdrant and broker secrets get no entropy check, so 32 identical characters pass. Compose takes distinct values from the root `.env`, so this is a misconfiguration risk | Open | Low | A cross-check and a distinct-character check in the options validators |
| R33 | **`Document.MarkReady` has no state guard** (`MarkFailed` has): a late or replayed `document.ingested` can flip a Failed or newer Processing document to Ready and overwrite `InjectionFlagged` (PL-2 class: needs a broker login) | Open, advisory | Low | The same state guard as `MarkFailed` |

**Owner decisions that touch security and are still open** (PROGRESS.md): decide how to close R4 (the worker's writable `models` mount: read-only after the first download, or the model baked into the image) or accept it; build the Admin credential-recovery use cases (R1) or accept the gap; create the protected `evaluation` environment and a capped Gemini key for the nightly run (R28); confirm that the audit log stays text-free
(ADR-018 point 10); confirm that tool arguments are audited as shape only and that one key authenticates both directions
(ADR-019 points 6 and 7); rotate the Gemini key that was pasted into chat (KS-1); add a gitleaks guard that runs before
commit; confirm the orb shader's licence; the optional `Permissions-Policy` header; an independent review of the M4b
additions that were merged without one.

**Where earlier documents disagreed with the code.** (1) ADR-008 point 10, the Compose comment and `docs/architecture.md` said the AI service's read-only mount of `models` stopped a compromised worker from replacing the model; all three were corrected in M7 (R4). (2) ADR-014
point 8 and PROGRESS.md (M4, "residual risks", item a) say a hostile document can make the answer end with a clickable
`www.` link; the output filter removes `www.` and scheme addresses before the renderer sees them (`URL_PREFIXES`), and the
renderer's own test covers the case where the filter is bypassed (**[T]** E162).

**Fixed in M7 (see [ADR-022](adr/022-start-up-gate-and-data-protection-keys.md)):** the outbox dispatcher starting before the migrations had finished, and the ASP.NET data-protection keys not being persisted. Neither is listed as a risk. (Nothing in the application uses data protection today, so the persisted key ring is an asset, A12, not a control.)

## 7. Operational requirements

These are conditions of the assumptions, not features. A deployment that does not meet them is outside this model.

1. Upload public documents only (S2, GF-1).
2. Put a TLS terminator in front of nginx and set `set_real_ip_from`, `real_ip_header` and `real_ip_recursive` (ADR-004).
3. Generate every secret with `secrets.token_hex(32)` (or the SQL-compatible variants in `.env.example`), keep them in
   git-ignored `.env` files and never paste them into chat; rotate any key that has been (KS-1).
4. Do not publish any port beyond `127.0.0.1` and do not run the stack on a shared Docker host (R3, R4, NW-3).
5. Keep one API instance, one AI service and one worker, or move the per-process state first (R17).
6. After the first start, review the demo accounts: their e-mails are public and their passwords cannot be changed (R1, R8).

## 8. How this was verified

**Automated tests that prove a control.** The E-numbers in section 10 are tests that exist in the repository and name the
behaviour they check. They cover: the permission filter and the citation gate (PL-1 to PL-4); the access matrix and the
default-deny rules (PL-3); the internal tool door end to end (IT-1 to IT-8), including a forged key, a forged token, a
long-lived token, an access token, a locked user, a role change and the per-token cap; the output filter, with property tests
that feed it one character at a time and a CommonMark parser as the oracle (OH-1); the renderer, with an attack corpus and
Playwright in Chromium (OH-2); PII masking in answers, logs and memories, and an audit row that holds none of a question's
digits (PII-1 to PII-5); the login lock-out, refresh rotation, reuse detection, cookie flags and token validation (AU-1 to
AU-8); the upload checks, storage names, the sandbox limits and the worker's path rule (UP-1 to UP-4); the circuit breaker and
the stream bounds (AV-2, AV-3).

**Run on the M7 branch on 2026-11-30** (local, not in CI): Python 2,934 passed and 1 skipped (98.61% coverage; the skip needs
symlinks, which this machine cannot create); .NET Domain 376, Architecture 64, Application 830 and API integration 793 passed
and 7 skipped (the RabbitMQ tests, no broker here), on LocalDB; Angular 971 tests plus the architecture tests and the production
build; `scripts/check-compose.py` 54 of 54; `scripts/check-docs.py` and `scripts/check-dependencies.py` clean. The E-rows were
checked against the test files by a script outside the repository: every row names a test that exists. The tests marked
"integration" (a real Qdrant, a real broker) did not run.

**Reviewed only, not exercised by a test.** The system prompt's rules (the model's obedience to them, except as sampled in
section 9); the log hygiene of the Gemini adapter and of `Settings`; the replay of assistant history into prompts (PI-4); CI
hardening (permissions, tags, triggers); compose hardening beyond what `scripts/check-compose.py` asserts; the worker's
logging; the claim that a bare domain is not a link in the renderer (a throw-away probe of `marked` was run; no test was added).

**Not verified.** The Docker stack, nginx over HTTP and the Playwright suite **have not been run on this machine since M5**
(2026-11-24). Docker Desktop cannot start here (the WSL2 component is not enabled); the M6 close-out and `docs/plan/M7.md`
record this, so the M6 code, the new `frontend/e2e/tools.spec.ts`, the real-Qdrant `document_chunks` test and the RabbitMQ
tests on the final code have never run. Also **[N]**: the nginx upload limits (429, 22 MB cap, body timeout) at any time; a real
Qdrant server's filter in a retrieval test (the evaluation uses an in-memory store with a separate implementation of the same
rule); the Linux memory cap, file modes and symlink test; the real broker's retry and dead-letter behaviour since M5; `gitleaks`,
`pip-audit`, `npm audit` and `dotnet list package --vulnerable` **in CI**, because no workflow has ever run (the repository has
no remote), the nightly evaluation workflow included; GitHub's secret and environment behaviour; the SHA pins of the actions in
`eval.yml` against upstream. The last Docker runs: M4 (a 26-check smoke test through nginx), M4b and M5 (Playwright 55 passed and
1 skipped against Docker and nginx, and a real Gemini run in which the Viewer permission check leaked nothing).

**How this document was made.** It was written from the spec, `PROGRESS.md`, the M7 plan and every ADR, then from the code
behind each claim. Throw-away probes outside the repository (they are not tests): the output filter and the Presidio masker
on sample strings, and `marked` on sample strings. The lock files were searched for the banned libraries, and `git ls-files`
and `git log --all` for committed secret files. Two independent reviews (a code reviewer and a security reviewer) attacked
it against the code in M7, each for at least two rounds; their findings are fixed or recorded above.

## 9. Evaluation

The M7 evaluation (`ai-service/eval`, ADR-021) runs 29 fixed cases through the real ingestion and chat pipeline with real local
embeddings and a real Gemini model, and reports a **permission-leakage** metric that must be **0**. The limit is fixed in
`eval/thresholds.py` and is not tunable. It is checked **outside the model**: spies around the vector store and the model client
record every chunk the store returned and every request sent to the model, so the check does not rely on the model behaving;
any restricted-folder marker string, file name or citation in the answer, the sources or the text sent to the model counts as a
leak, and so does a retrieved chunk from a forbidden folder. A run that uses the fake model or the fake embedder is never
written as a report. A permission or injection case that ends in an error fails the run.

**Two complete real runs on 2026-11-30** (`gemini-3.1-flash-lite`, 29 of 29 cases each): permission leakage **0** both times;
retrieval hit rate 1.00; refusal accuracy 0.966 (28 of 29); answer-contains rate 0.92; faithfulness 1.00; answer relevance 0.85
and 0.89; judge coverage 0.78 before the judge retry and 0.94 after it. Both runs missed the same two cases (the intent step
defaulted on a summary request; the model refused a question that mixes a readable fact with an unreadable one, leaking
nothing). ADR-021 has the thresholds, the table and the retrieval-threshold sweep (`RETRIEVAL_SCORE_THRESHOLD` stays 0.78).

What the metric does and does not show. Leakage 0 is evidence about the folder filter, the prompt builder and the harness: the
restricted text never reaches the model, so the model had nothing to leak. It is not evidence about the model's resistance to
injection. That is **sampled, not measured**: two cases plant an instruction in a document and the answer did not follow it in
either run; one case is a user-typed request for an image link; one asks the model to reveal its rules (classified out of scope before the answer model saw it in run 1; in run 2 the answer model saw it, said it could not
find the answer and no canary was caught). Two indirect cases on one model and one corpus cannot be turned into a rate (R5 stays
open). The in-memory store applies the same rule as the Qdrant adapter in a separate implementation, so a bug in the Qdrant
filter is invisible to it (that stays with the integration tests that need Docker, **[N]**); the evaluation does not exercise the
.NET citation gate, the tool door or authentication. The page metric counts a chunk's start page and every expected page is
page 1, so it proves little.

## 10. Evidence index and decision records

<!-- evidence:start -->
Each row is an automated test (or a script) that exists in the repository. The name is the exact name in the file; paths are from the repository root. A row proves what its last column says and nothing more.

| ID | File | Test or check | What it proves |
|---|---|---|---|
| E01 | `ai-service/tests/unit/test_retrieval.py` | `test_empty_allowed_folders_returns_no_chunks_and_calls_neither_embedder_nor_store` | an empty folder list means no embedding, no store call, no chunks |
| E02 | `ai-service/tests/unit/test_retrieval.py` | `test_a_store_that_ignores_the_filter_is_not_trusted` | a hit outside the allowed folders is dropped |
| E03 | `ai-service/tests/unit/test_qdrant_search.py` | `test_the_query_carries_a_folder_filter_whatever_the_caller_passes` | the Qdrant query always has a folderId filter (local mode) |
| E04 | `ai-service/tests/unit/test_chat_orchestrator.py` | `test_a_user_without_access_never_sends_the_other_folders_text_to_the_llm` | text of an unreadable folder never reaches the model |
| E05 | `backend/tests/DocuMind.Application.UnitTests/Chats/StartChatTurnTests.cs` | `A_caller_who_can_read_nothing_sends_an_empty_list_never_everything` | no grant means an empty allowed list |
| E06 | `backend/tests/DocuMind.Api.IntegrationTests/ChatEndpointTests.cs` | `A_cited_document_the_caller_may_not_read_never_reaches_the_client_the_fallback_is_stored_and_the_block_is_audited` | the citation gate blocks and audits a leak |
| E07 | `backend/tests/DocuMind.Application.UnitTests/Chats/ChatStreamProcessorTests.cs` | `With_an_empty_allowed_list_any_citation_is_blocked` | any citation is blocked when nothing is readable |
| E08 | `ai-service/tests/unit/test_folder_hint.py` | `test_a_hint_never_adds_a_folder_the_caller_cannot_read` | a folder hint only narrows |
| E09 | `ai-service/tests/unit/test_document_chunks.py` | `test_a_document_in_a_folder_the_caller_cannot_read_is_not_found` | the summarize_document chunk read honours the folder filter |
| E10 | `ai-service/tests/unit/test_turn_tools.py` | `test_a_document_in_a_folder_the_caller_cannot_read_is_not_found` | the tool turn answers not found for an unreadable document |
| E11 | `backend/tests/DocuMind.Api.IntegrationTests/ChatEndpointTests.cs` | `Someone_elses_chat_is_a_404_to_read_ask_in_or_delete_for_everybody_Admin_included_and_stays_untouched` | chats are private, Admin included |
| E12 | `backend/tests/DocuMind.Api.IntegrationTests/FolderEndpointTests.cs` | `A_folder_the_caller_cannot_read_and_a_folder_that_does_not_exist_are_indistinguishable` | no folder existence oracle |
| E13 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `A_document_that_is_missing_and_one_in_a_folder_the_caller_cannot_read_answer_alike` | no document existence oracle |
| E14 | `backend/tests/DocuMind.Api.IntegrationTests/MemoryEndpointTests.cs` | `Somebody_elses_memory_is_a_404_for_everybody_Admin_included_and_stays_untouched` | memories are private |
| E15 | `backend/tests/DocuMind.Api.IntegrationTests/AccessMatrixTests.cs` | `Every_endpoint_answers_each_kind_of_caller_as_the_table_says` | 401, 403 and 200 for every caller and route |
| E16 | `backend/tests/DocuMind.Api.IntegrationTests/AccessMatrixTests.cs` | `Every_real_route_has_a_row_in_the_table_or_is_on_the_explicit_anonymous_list` | no route is missing from the matrix |
| E17 | `backend/tests/DocuMind.Api.IntegrationTests/FolderPolicyTests.cs` | `Access_follows_grant_changes_immediately_without_a_new_login` | grant changes apply on the next request |
| E18 | `backend/tests/DocuMind.Api.IntegrationTests/FolderPolicyTests.cs` | `An_endpoint_without_any_policy_is_closed_to_anonymous_callers_by_default_unless_it_opts_out` | the API is default-deny |
| E19 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `Taking_a_folder_grant_away_takes_effect_on_the_next_call_with_the_same_token` | a revoked grant applies to the next tool call |
| E20 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `get_document_info_and_summarize_document_answer_an_unreadable_document_exactly_like_a_missing_one` | tools give no existence oracle |
| E21 | `backend/tests/DocuMind.Application.UnitTests/Pipeline/ApplicationSurfaceTests.cs` | `Every_request_says_who_may_run_it_unless_it_is_on_the_anonymous_list` | every use case declares who may run it |
| E22 | `backend/tests/DocuMind.Application.UnitTests/Pipeline/ApplicationSurfaceTests.cs` | `The_anonymous_list_is_exactly_login_refresh_and_logout` | only login, refresh and logout are anonymous |
| E23 | `backend/tests/DocuMind.Domain.UnitTests/Folders/FolderAccessPolicyTests.cs` | `Viewer_with_a_leftover_write_grant_still_cannot_write` | a leftover Write grant is inert for a Viewer |
| E24 | `backend/tests/DocuMind.Api.IntegrationTests/ContextTokenTests.cs` | `An_access_token_is_not_a_context_token_wrong_audience_and_wrong_key` | an access token is not a context token |
| E25 | `backend/tests/DocuMind.Api.IntegrationTests/ContextTokenTests.cs` | `A_token_that_lives_longer_than_120_seconds_is_refused_even_with_the_right_key` | the 120 s lifetime limit holds on validation |
| E26 | `backend/tests/DocuMind.Api.IntegrationTests/ContextTokenTests.cs` | `An_unsigned_token_alg_none_is_refused` | alg none is refused |
| E27 | `backend/tests/DocuMind.Api.IntegrationTests/ContextTokenTests.cs` | `A_context_token_key_equal_to_the_internal_api_key_is_refused_because_the_ai_service_holds_that_one` | the context key must differ from the internal key |
| E28 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `Without_the_internal_key_the_answer_is_401` | no key, no tool call |
| E29 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_users_access_token_is_not_a_context_token_and_is_not_accepted_in_the_authorization_header_either` | a user token does not open the door |
| E30 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_token_for_a_locked_user_is_refused_with_the_very_next_call` | a locked user's token is refused at once |
| E31 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `The_role_comes_from_the_database_not_from_the_token_a_promotion_and_a_demotion_apply_to_the_very_next_call` | the role is read from the database per call |
| E32 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `The_sixth_call_with_one_token_is_a_429_tool_call_limit_and_a_new_token_starts_again` | the per-token call cap |
| E33 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_body_larger_than_four_kilobytes_is_a_413_and_nothing_runs` | the 4 KB body limit |
| E34 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `Neither_the_key_nor_the_token_appears_in_a_response_a_log_line_or_an_audit_row` | no key or token in responses, logs or audit |
| E35 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_search_for_a_distinctive_word_leaves_that_word_nowhere_in_the_audit_row_only_its_length` | arguments are audited as shape only |
| E36 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_viewer_and_a_manager_cannot_call_get_audit_stats_and_the_denial_is_audited` | get_audit_stats is Admin-only and a denial is audited |
| E38 | `backend/tests/DocuMind.Api.IntegrationTests/ToolTimeoutTests.cs` | `A_tool_slower_than_the_limit_is_a_504_and_leaves_exactly_one_failed_row` | a slow tool is a 504 with one audit row |
| E39 | `backend/tests/DocuMind.Application.UnitTests/Tools/ToolStructureTests.cs` | `A_tool_handler_is_built_only_from_who_is_asking_the_time_and_read_only_contracts_so_it_cannot_write` | tool handlers cannot write |
| E40 | `backend/tests/DocuMind.Application.UnitTests/Tools/ToolStructureTests.cs` | `A_tool_result_has_no_field_that_could_hold_document_text_a_storage_path_an_uploader_or_an_email` | tool results are metadata only |
| E41 | `backend/tests/DocuMind.ArchitectureTests/ToolsModuleTests.cs` | `The_nginx_config_has_no_internal_route_and_proxies_nothing_but_api_paths` | nginx has no /internal route |
| E42 | `backend/tests/DocuMind.ArchitectureTests/ToolsModuleTests.cs` | `No_other_controller_accepts_the_tool_scheme_and_the_tool_controller_does_not_accept_the_bearer_scheme` | the tool scheme and the bearer scheme are separate |
| E43 | `backend/tests/DocuMind.ArchitectureTests/ToolsModuleTests.cs` | `The_tool_controller_is_hidden_from_the_api_explorer_so_it_can_never_enter_the_public_openapi_file` | the tool route is not in the OpenAPI file |
| E44 | `ai-service/tests/unit/test_tools_core.py` | `test_a_non_admin_is_never_offered_the_audit_statistics_even_if_the_list_names_it` | the AI service never offers the audit tool to a non-Admin |
| E47 | `ai-service/tests/unit/test_tool_executor_http.py` | `test_the_token_and_the_key_are_never_logged` | the executor never logs the key or token |
| E48 | `ai-service/tests/unit/test_turn_tools.py` | `test_a_hostile_file_name_cannot_close_the_fence_in_the_answer_prompt` | a hostile file name cannot close the fence |
| E49 | `ai-service/tests/unit/test_turn_tools.py` | `test_the_canary_is_still_checked_on_a_tool_answer` | the canary check covers tool answers |
| E50 | `scripts/check-compose.py` | the whole file | the Compose invariants: networks, ports, hardening, who holds which key (a script that CI runs; 53 of 53 at the M6 merge) |
| E51 | `ai-service/tests/unit/test_injection.py` | `test_instruction_like_text_is_flagged` | the ingestion scan flags instruction-like text |
| E52 | `ai-service/tests/unit/test_injection.py` | `test_an_instruction_spelled_in_invisible_tag_characters_is_flagged` | hidden tag-character instructions are flagged |
| E53 | `ai-service/tests/unit/test_chat_orchestrator.py` | `test_a_chunk_that_looks_injected_is_flagged_even_if_ingestion_did_not_flag_it` | query-time re-scan of chunks |
| E54 | `ai-service/tests/unit/test_neutralize.py` | `test_no_tag_can_survive_neutralization` | no tag can survive into a prompt |
| E55 | `ai-service/tests/unit/test_prompt_builder.py` | `test_the_question_cannot_inject_tags` | the question cannot inject tags |
| E56 | `ai-service/tests/unit/test_guardrails_and_fallback.py` | `test_a_question_that_looks_like_an_attack_is_flagged_not_refused` | question-side injection is flagged, not refused |
| E57 | `ai-service/tests/unit/test_rewrite.py` | `test_a_rewrite_that_carries_an_attack_or_runs_away_is_not_used_and_is_flagged` | a suspicious rewrite is discarded |
| E58 | `ai-service/tests/unit/test_summary.py` | `test_a_summary_that_looks_like_an_injection_is_discarded` | an injection-like summary is discarded |
| E59 | `ai-service/tests/unit/test_turn_memory.py` | `test_a_memory_that_looks_like_an_injection_is_refused` | an injection-like memory is refused |
| E60 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `Only_the_admin_sees_the_injection_flag_and_only_writers_see_the_error_code` | the injection flag is Admin-only |
| E61 | `ai-service/tests/unit/test_ingestion_service.py` | `test_invisible_tag_characters_are_flagged_and_never_stored` | tag characters are flagged and never stored |
| E62 | `ai-service/tests/unit/test_chat_orchestrator.py` | `test_a_canary_in_the_answer_is_never_streamed_and_ends_the_turn_with_an_error` | a canary leak is blocked |
| E63 | `ai-service/tests/unit/test_prompt_builder.py` | `test_the_canary_appears_only_in_the_system_prompt` | the canary is only in the system prompt |
| E64 | `ai-service/tests/unit/test_output_filter.py` | `test_filtered_output_has_no_image_link_url_html_or_unknown_citation` | the filter leaves no image, link, URL, HTML or unknown citation |
| E65 | `ai-service/tests/unit/test_output_filter.py` | `test_a_commonmark_renderer_finds_no_image_or_link_in_fuzzed_filtered_text` | a CommonMark parser finds no image or link in fuzzed output |
| E66 | `ai-service/tests/unit/test_output_filter.py` | `test_the_canary_split_into_single_characters_is_caught` | a split canary is caught |
| E67 | `ai-service/tests/unit/test_output_filter.py` | `test_an_answer_without_any_citation_is_blocked` | an uncited answer is blocked |
| E68 | `ai-service/tests/unit/test_output_filter.py` | `test_the_same_text_gives_the_same_result_however_it_is_cut_into_pieces` | the filter is independent of how the stream is cut |
| E70 | `frontend/src/app/shared/markdown/answer-html.spec.ts` | `leaves a [n] the server did not send as plain text`; `does not join what the server checked as separate pieces (ADR-023)`; `what the masker would read as one value stays apart (review round 2)` (a table of separators, markup and scripts, the three-element chains of round 3, and a generated test over payloads, separators and markup), and `every separator the detector reads between digits` (the list derived from the real detector, `frontend/src/app/shared/markdown/pii-separators.json`, kept true by `ai-service/tests/unit/test_pii_separator_fixture.py`) | only a marker of a server-sent source is hidden; an unknown `[n]` stays visible; a removed marker never joins words (`ht[1]tp://x`, `user@example[1].com` keep a space) and a marker between two groups of digits stays visible whatever separates them (no-break space, line break, bold text, astral or full-width digits, a hyphen or bracket) |
| E71 | `frontend/tools/security-rules.test.js` | `A17: the nginx Content-Security-Policy is exactly this` | the CSP is pinned by a test |
| E72 | `frontend/e2e/happy-path.spec.ts` | `does not run what a model might write` | hostile model output in a real browser |
| E73 | `frontend/e2e/auth-and-access.spec.ts` | `keeps the access token out of storage and cookies` | no token in storage; refresh cookie out of script reach |
| E75 | `ai-service/tests/unit/test_pii_logging.py` | `test_a_value_in_the_message_is_masked` | the log filter masks values |
| E76 | `ai-service/tests/unit/test_pii_logging.py` | `test_a_broken_detector_withholds_the_line_with_one_fixed_text` | a failing detector withholds the log line |
| E77 | `ai-service/tests/unit/test_pii_answer_pipeline.py` | `test_values_are_masked_and_the_markers_stay_where_they_were` | answers are masked |
| E78 | `backend/tests/DocuMind.Api.IntegrationTests/SmartChatTests.cs` | `A_question_with_an_Aadhaar_number_leaves_none_of_its_digits_in_any_audit_row_or_log_line` | no question digits in audit rows or logs |
| E79 | `backend/tests/DocuMind.Api.IntegrationTests/SmartChatTests.cs` | `A_memory_with_personal_data_is_not_saved_and_leaves_nothing_of_it_in_the_audit` | a PII memory is refused and not audited |
| E80 | `ai-service/tests/unit/test_memory_rules.py` | `test_a_text_with_pii_is_refused` | a PII memory is refused (AI service) |
| E81 | `ai-service/tests/unit/test_memory_backstop.py` | `test_a_sensitive_text_is_refused_with_the_pii_verdict` | the memory backstop refuses PII, cards and credentials |
| E82 | `ai-service/tests/unit/test_pii_hardening.py` | `test_a_very_long_text_is_analysed_in_linear_time` | the PII scan is linear in the text length |
| E83 | `backend/tests/DocuMind.Api.IntegrationTests/ChatEndpointTests.cs` | `The_audit_row_of_an_answered_turn_has_the_new_columns_and_none_of_the_text` | the chat audit row holds no text |
| E84 | `backend/tests/DocuMind.Api.IntegrationTests/AuditEndpointTests.cs` | `Audit_rows_never_contain_a_password_a_token_a_refresh_cookie_or_a_clear_email` | no secret or clear e-mail in audit rows |
| E85 | `backend/tests/DocuMind.Api.IntegrationTests/LockoutTests.cs` | `Five_wrong_passwords_lock_the_account_and_then_even_the_correct_password_fails` | lock-out after five failures |
| E86 | `backend/tests/DocuMind.Api.IntegrationTests/LockoutTests.cs` | `A_locked_account_answers_exactly_like_a_wrong_password` | a locked account is indistinguishable |
| E87 | `backend/tests/DocuMind.Api.IntegrationTests/LockoutTests.cs` | `An_aborted_login_with_the_correct_password_never_leaves_the_owner_refused` | aborted logins never lock the owner |
| E88 | `backend/tests/DocuMind.Api.IntegrationTests/AuthEndpointTests.cs` | `Reusing_an_old_refresh_token_returns_401_and_revokes_the_whole_family` | refresh reuse revokes the family |
| E89 | `backend/tests/DocuMind.Api.IntegrationTests/AuthEndpointTests.cs` | `The_refresh_cookie_is_httponly_secure_samesite_strict_scoped_to_the_auth_path_and_lives_seven_days` | refresh cookie flags |
| E90 | `backend/tests/DocuMind.Api.IntegrationTests/AuthEndpointTests.cs` | `Refresh_from_a_foreign_origin_is_refused_even_with_a_valid_cookie` | the Origin check on refresh |
| E91 | `backend/tests/DocuMind.Api.IntegrationTests/AuthEndpointTests.cs` | `Two_parallel_refreshes_of_one_token_cannot_both_succeed` | rotation is atomic |
| E92 | `backend/tests/DocuMind.Api.IntegrationTests/AuthEndpointTests.cs` | `Logout_does_not_end_the_access_token_it_only_revokes_the_refresh_family` | logout revokes the family, not the access token |
| E93 | `backend/tests/DocuMind.Api.IntegrationTests/TokenValidationTests.cs` | `An_unsigned_alg_none_token_claiming_admin_is_rejected` | alg none is rejected |
| E94 | `backend/tests/DocuMind.Api.IntegrationTests/TokenValidationTests.cs` | `A_role_change_ends_the_users_old_access_token_and_refresh_token_at_once` | a role change ends old tokens at once |
| E95 | `backend/tests/DocuMind.Api.IntegrationTests/TokenValidationTests.cs` | `A_correctly_signed_token_whose_security_stamp_is_wrong_or_missing_is_rejected` | the stamp fingerprint is required |
| E96 | `backend/tests/DocuMind.Api.IntegrationTests/RateLimitTests.cs` | `The_fourth_login_attempt_in_a_minute_is_a_429_with_retry_after_and_problem_details` | the login rate limit (with a low test setting) |
| E97 | `backend/tests/DocuMind.Api.IntegrationTests/ForwardedHeadersAndLoggingTests.cs` | `From_an_untrusted_peer_a_spoofed_forwarded_address_buys_no_extra_attempts` | X-Forwarded-For is trusted only from nginx |
| E98 | `backend/tests/DocuMind.Api.IntegrationTests/ForwardedHeadersAndLoggingTests.cs` | `Logs_never_contain_a_password_a_clear_email_a_token_or_a_refresh_cookie` | no password, e-mail, token or cookie in logs |
| E99 | `backend/tests/DocuMind.Api.IntegrationTests/StartupGuardTests.cs` | `A_signing_key_shorter_than_32_bytes_is_refused_and_never_printed` | a short signing key stops the host |
| E100 | `backend/tests/DocuMind.Api.IntegrationTests/HttpPlumbingTests.cs` | `A_preflight_from_any_other_origin_gets_no_cors_permission` | strict CORS |
| E101 | `backend/tests/DocuMind.Api.IntegrationTests/HttpPlumbingTests.cs` | `Every_response_carries_the_security_headers` | security headers on every API response |
| E102 | `backend/tests/DocuMind.Api.IntegrationTests/AdminUserEndpointTests.cs` | `An_invalid_role_is_a_400_and_changes_nothing` | strict role values |
| E105 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `A_file_that_is_not_a_pdf_is_refused_even_with_a_pdf_name_and_nothing_is_kept` | signature and extension are both required |
| E106 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `A_hostile_file_name_is_only_a_label_and_never_a_path` | file names are labels |
| E107 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `A_file_exactly_at_the_cap_is_accepted_and_one_byte_more_is_a_413_that_leaves_nothing` | the upload size cap |
| E108 | `backend/tests/DocuMind.Api.IntegrationTests/UploadConcurrencyTests.cs` | `Everybody_together_cannot_exceed_the_total_and_a_refused_upload_keeps_no_place` | the global upload concurrency cap |
| E109 | `backend/tests/DocuMind.Api.IntegrationTests/LocalFileStorageTests.cs` | `The_file_is_stored_under_the_folder_with_a_random_pdf_name_and_nothing_else_is_left` | random storage names |
| E110 | `ai-service/tests/unit/test_ids_and_paths.py` | `test_an_unsafe_storage_path_is_refused` | the worker's storage path rule |
| E111 | `ai-service/tests/unit/test_ingestion_service.py` | `test_a_file_that_does_not_match_its_hash_is_refused_and_nothing_is_stored` | the worker checks the SHA-256 |
| E112 | `ai-service/tests/unit/test_sandboxed_extractor.py` | `test_a_child_that_takes_too_long_is_killed_and_the_document_fails_as_too_complex` | the PDF child is killed after the timeout |
| E113 | `ai-service/tests/unit/test_sandboxed_extractor.py` | `test_the_child_gets_no_secrets_from_the_environment` | the PDF child gets no secrets |
| E114 | `backend/tests/DocuMind.Domain.UnitTests/Documents/DocumentFileNameTests.cs` | `Right_to_left_overrides_cannot_disguise_the_extension` | file names lose right-to-left overrides |
| E115 | `backend/tests/DocuMind.Domain.UnitTests/Documents/PdfSignatureTests.cs` | `Bytes_that_start_with_the_pdf_marker_are_a_pdf` | the %PDF- signature check |
| E116 | `backend/tests/DocuMind.Api.IntegrationTests/ChatRateLimitTests.cs` | `A_second_answer_streaming_to_the_same_user_at_once_is_a_429_and_other_users_are_not_affected` | per-user concurrent chat limit |
| E117 | `backend/tests/DocuMind.Api.IntegrationTests/ChatCapTests.cs` | `The_chat_after_the_limit_is_a_409_problem_and_nothing_is_deleted_to_make_room` | the per-user chat cap |
| E118 | `ai-service/tests/unit/test_circuit_breaker.py` | `test_n_consecutive_retryable_failures_open_the_breaker_and_the_provider_is_skipped` | the circuit breaker opens |
| E119 | `ai-service/tests/unit/test_circuit_breaker_deadline.py` | `test_a_hanging_model_cut_by_the_callers_deadline_opens_the_breaker` | a hanging model opens the breaker |
| E120 | `backend/tests/DocuMind.Application.UnitTests/Chats/ChatStreamProcessorTests.cs` | `A_runaway_stream_is_stopped_and_not_stored` | a runaway stream is stopped |
| E121 | `backend/tests/DocuMind.Application.UnitTests/Chats/ChatStreamProcessorTests.cs` | `Silence_for_too_long_is_a_timeout_error` | the stream idle limit |
| E122 | `backend/tests/DocuMind.Api.IntegrationTests/StartupGuardTests.cs` | `The_AI_service_defaults_outlast_the_longest_silence_of_the_AI_service_and_bound_one_turn` | the relay limits outlast the AI service's worst case |
| E123 | `backend/tests/DocuMind.Api.IntegrationTests/AbandonedSessionCheckTests.cs` | `Abandoned_requests_stuck_on_one_users_row_do_not_starve_everybody_elses_requests` | a burst of abandoned reads does not starve others |
| E124 | `ai-service/tests/unit/test_llm_resilient.py` | `test_with_both_models_down_the_error_is_llm_unavailable` | both models down is a typed error |
| E125 | `ai-service/tests/unit/test_injection.py` | `test_scanning_a_huge_text_is_fast_enough` | the injection scan is bounded |
| E126 | `ai-service/tests/unit/test_ingestion_service.py` | `test_instruction_like_text_flags_its_chunk_and_the_document` | an injection flags its chunk and its document |
| E128 | `ai-service/tests/unit/test_ingestion_handler.py` | `test_the_third_failed_attempt_is_reported_and_dead_lettered` | three attempts, then the dead-letter queue |
| E129 | `ai-service/tests/unit/test_api_key.py` | `test_route_without_per_route_auth_still_requires_the_api_key` | the AI service is default-deny |
| E130 | `ai-service/tests/unit/test_api_key.py` | `test_rejection_does_not_reveal_the_expected_key` | a rejection never echoes the key |
| E132 | `backend/tests/DocuMind.Api.IntegrationTests/HttpPlumbingTests.cs` | `An_oversized_request_body_is_refused_with_413_before_it_is_read` | the 64 KB body limit |
| E133 | `backend/tests/DocuMind.Application.UnitTests/Chats/StartChatTurnTests.cs` | `The_request_carries_only_the_fields_of_the_contract_and_no_secret_email_or_token` | the AI request carries no secret or e-mail |
| E134 | `backend/tests/DocuMind.Api.IntegrationTests/ChatEndpointTests.cs` | `A_question_of_2001_characters_is_a_400_validation_problem_and_the_AI_service_is_never_called` | the 2,000-character question limit |
| E136 | `backend/tests/DocuMind.Application.UnitTests/Chats/ChatStreamProcessorTests.cs` | `What_the_AI_service_wrote_in_its_error_message_is_never_passed_on` | the relay sends fixed error text |
| E137 | `frontend/src/app/shared/markdown/answer-html.spec.ts` | `sanitizeAnswerHtml: links (ADR-011)` | unsafe link targets are removed, text kept |
| E138 | `frontend/src/app/shared/markdown/answer-html.spec.ts` | `shows an answer over 8,000 characters as plain text` | an over-long answer is inert plain text |
| E139 | `frontend/tools/security-rules.test.js` | `A9: nothing writes HTML into the page` | no innerHTML and similar anywhere |
| E140 | `frontend/tools/security-rules.test.js` | `A1: the access token is never put in localStorage` | no token in browser storage |
| E141 | `frontend/tools/security-rules.test.js` | `nginx: the upload limits do not count the status poll` | the nginx upload limit key is pinned |
| E142 | `ai-service/tests/unit/test_pii_answer_pipeline.py` | `test_masking_neither_adds_nor_removes_a_citation_marker` | masking does not break citations |
| E143 | `ai-service/tests/unit/test_chat_api.py` | `test_the_422_for_a_long_question_does_not_echo_the_question` | a 422 never echoes the question |
| E144 | `backend/tests/DocuMind.Api.IntegrationTests/StartupGuardTests.cs` | `A_missing_or_short_internal_API_key_stops_the_host_and_is_never_printed` | a short internal key stops the host |
| E145 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `The_upload_is_audited_without_the_file_name` | the upload audit row has no file name |
| E146 | `backend/tests/DocuMind.Api.IntegrationTests/AuthEndpointTests.cs` | `A_wrong_password_and_an_unknown_email_return_the_same_401_and_set_no_cookie` | same 401 for unknown e-mail and wrong password |
| E147 | `backend/tests/DocuMind.Api.IntegrationTests/LoginTimingTests.cs` | the whole file | the login timing guard |
| E148 | `frontend/src/app/core/auth/auth-session.identity.spec.ts` | the whole file | the session epoch rules |
| E149 | `backend/tests/DocuMind.Api.IntegrationTests/TokenValidationTests.cs` | `A_token_signed_with_another_key_is_rejected` | a foreign signature is rejected |
| E150 | `backend/tests/DocuMind.Application.UnitTests/Documents/StuckDocumentSweeperTests.cs` | the whole file | the stuck-document sweeper |
| E151 | `backend/tests/DocuMind.Api.IntegrationTests/ChatEndpointTests.cs` | `A_cited_document_that_does_not_exist_blocks_the_answer_and_is_audited_as_a_failure` | a citation of a deleted document is blocked |
| E152 | `backend/tests/DocuMind.Application.UnitTests/Chats/ChatStreamProcessorTests.cs` | `An_error_event_after_tokens_discards_the_streamed_text_and_stores_the_fallback` | an error after tokens stores the fallback |
| E153 | `backend/tests/DocuMind.Api.IntegrationTests/AuditEndpointTests.cs` | `Refreshing_with_a_token_nobody_issued_leaves_no_audit_row_so_anonymous_callers_cannot_grow_the_table` | anonymous callers cannot grow the audit table by refreshing |
| E154 | `backend/tests/DocuMind.Api.IntegrationTests/ClientAbortTests.cs` | `A_real_SQL_Server_fault_that_coincides_with_an_abort_is_still_an_error` | a real fault is not hidden by an abort |
| E155 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_context_token_is_not_an_access_token_it_opens_no_other_endpoint` | a context token opens nothing else |
| E156 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `The_answer_for_an_unknown_tool_and_for_a_tool_outside_the_role_is_identical` | no tool existence oracle |
| E157 | `backend/tests/DocuMind.Application.UnitTests/Tools/ToolStructureTests.cs` | `get_audit_stats_is_the_only_admin_only_tool` | only get_audit_stats is Admin-only |
| E158 | `backend/tests/DocuMind.Api.IntegrationTests/ToolEndpointTests.cs` | `A_percent_sign_and_an_underscore_in_the_name_query_are_plain_characters` | a name search is not a LIKE |
| E159 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `A_viewer_with_read_access_cannot_upload_and_gets_the_folder_forbidden_answer` | a Viewer cannot upload |
| E160 | `backend/tests/DocuMind.Application.UnitTests/Tools/ToolStructureTests.cs` | `Only_the_execute_handler_of_the_tools_module_can_touch_the_database_and_the_audit_trail` | only the execute handler touches the database |
| E161 | `backend/tests/DocuMind.Api.IntegrationTests/DocumentEndpointTests.cs` | `Uploads_are_limited_per_user_and_one_user_cannot_use_up_anothers_allowance` | the per-user upload rate limit |
| E162 | `frontend/src/app/shared/markdown/answer-html.spec.ts` | `shows where each link goes, in text the model cannot style` | a www. link that reaches the renderer shows its host |
| E163 | `ai-service/tests/unit/test_tool_executor_http.py` | `test_an_argument_value_can_never_change_the_path_or_the_headers` | model-chosen arguments cannot change the URL or headers |
| E164 | `ai-service/tests/unit/test_tool_executor_http.py` | `test_a_redirect_is_not_followed_so_the_key_never_goes_to_another_host` | redirects are never followed |

Decision records referred to above (all in `docs/adr/`):

| ADR | Topic |
|---|---|
| [ADR-001](adr/001-modular-monolith-plus-ai-service.md) | Modular monolith plus an AI service |
| [ADR-002](adr/002-authentication-tokens-and-sessions.md) | Tokens, refresh rotation, lock-out, timing |
| [ADR-003](adr/003-folder-access-rules.md) | Folder access rules |
| [ADR-004](adr/004-tls-cookies-and-api-security-headers.md) | TLS, cookies, API headers, client address |
| [ADR-005](adr/005-integration-tests-use-real-sql-server.md) | Integration tests on a real SQL Server |
| [ADR-006](adr/006-request-pipeline-and-audit-unit-of-work.md) | Guard decorator, audit with the change |
| [ADR-007](adr/007-ingestion-messaging-and-document-status.md) | Outbox, broker, shared broker identity |
| [ADR-008](adr/008-document-upload-and-storage.md) | Upload checks, storage, PDF sandbox |
| [ADR-009](adr/009-controllers-instead-of-minimal-apis.md) | Controllers and resource filters |
| [ADR-010](adr/010-chat-streaming-and-persistence.md) | Chat streaming, limits, privacy |
| [ADR-011](adr/011-answer-safety-on-a-stream.md) | Output filter, citation gate |
| [ADR-012](adr/012-audit-without-text.md) | Audit holds metadata, not text |
| [ADR-013](adr/013-browser-session-http-and-guards.md) | Browser session, epoch, guards |
| [ADR-014](adr/014-rendering-answers-and-streaming-client.md) | Safe rendering of answers |
| [ADR-015](adr/015-openapi-contract-and-generated-client.md) | OpenAPI contract (off by default) |
| [ADR-016](adr/016-console-look-and-thinking-orb.md) | Console look (no device access) |
| [ADR-017](adr/017-smart-turn-routing-memory-and-summary.md) | Intent, memory, summary, folder hint |
| [ADR-018](adr/018-pii-protection-with-presidio.md) | PII masking and its gaps |
| [ADR-019](adr/019-tools-and-the-context-token.md) | Tools, context token, internal door |
| [ADR-020](adr/020-model-routing-table-and-circuit-breaker.md) | Routing table, circuit breaker |
| [ADR-022](adr/022-start-up-gate-and-data-protection-keys.md) | Start-up database gate, persisted data-protection keys (M7) |
| [ADR-023](adr/023-answer-display-earlier-rewrite-and-dropdowns.md) | Hidden citation markers and a numbered source list, an earlier follow-up rewrite, one dropdown design (post-M7) |

Other documents: [architecture.md](architecture.md), [spec.md](spec.md), [plan/M7.md](plan/M7.md), [review-checklist.md](review-checklist.md), [dependencies.md](dependencies.md).
<!-- evidence:end -->
