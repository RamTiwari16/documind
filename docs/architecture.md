# Architecture

This document describes what the code in this repository does. Each diagram was drawn from the code (class, file and queue
names are the real ones), not copied from `docs/spec.md`. Where the code and the spec differ, the difference is listed
under "Where the code differs from the spec" at the end of each section and again in one table at the bottom.
The decisions behind the choices are in `docs/adr/`; the threats and what answers them are in
[threat-model.md](threat-model.md).

What has been run is a separate question from what is drawn here. The diagrams describe the code. The Docker stack,
nginx and the Playwright suite last ran on the M5 code (2026-11-24, see `PROGRESS.md`); they have not been run for M6 or
M7 because Docker Desktop cannot start on the development machine (WSL2 is not enabled). The GitHub Actions workflows
have never run (nothing has been pushed).

Contents:

1. [System context and containers](#1-system-context-and-containers)
2. [Ingestion](#2-ingestion)
3. [One chat turn](#3-one-chat-turn)
4. [The tool call path](#4-the-tool-call-path)
5. [The permission model](#5-the-permission-model)
6. [Authentication and session](#6-authentication-and-session)
7. [Where the code differs from the spec](#7-where-the-code-differs-from-the-spec)

---

## 1. System context and containers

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

### What the diagram shows
- **Hugging Face is not drawn:** on its first start the worker downloads the e5 embedding model from there, over the
  internet, into the `models` volume.
- **Edge labels are the Docker network names** (`edge`, `data`, `messaging`, `ai`, `llm`, `search`, `ingest`). Two named
  volumes are not drawn: `files-data` (uploaded PDFs; the API writes it, the AI service and the worker mount it
  read-only) and `models` (the e5 embedding model; the worker writes it, the AI service mounts it read-only). **The
  worker's mount is read-write**, so code running as the worker (for example after a bug in the PDF parser) could replace
  the model that the AI service, which holds the Gemini key, loads next: this is risk R4 in the threat model and is still
  open, awaiting the owner's decision. A third volume, `api-keys`, holds the API's data-protection key ring (ADR-022);
  only the API mounts it.

- **Seven Docker networks, one per pair that must talk** (`edge`, `data`, `messaging`, `ai`, `llm`, `search`, `ingest`),
  defined in `docker-compose.yml`. The AI service is only on `ai`, `llm` and `search`, so only the API (and its own
  Qdrant and Ollama) can reach it. `scripts/check-compose.py` asserts these invariants against `docker compose config`.
- **nginx proxies `/api/` and serves static files.** There is no `/internal` location in `frontend/nginx.conf`, so
  the tool endpoint is not reachable through nginx. It is reachable on the API's own published port (`127.0.0.1:5080`);
  there it still needs the internal key and a valid context token (ADR-019, accepted).
- **Only the browser-facing and developer ports are published**, all on `127.0.0.1`. The AI service publishes none.
  Qdrant requires an API key; Ollama has no data in it.
- **The AI service and the worker still have outbound internet** (Gemini, the model download). The networks are not
  marked `internal`.
- **Our containers drop all capabilities and set `no-new-privileges`** (`x-hardening` in `docker-compose.yml`). Root
  filesystems are not read-only; that was never verified in Docker (`PROGRESS.md`).

### Who holds which secret

| Container | Holds | Does not hold |
|---|---|---|
| `api` | `JWT_SIGNING_KEY`, `TOOLS_CONTEXT_TOKEN_KEY`, `INTERNAL_API_KEY`, the least-privilege SQL login `documind_app`, the RabbitMQ login, the three `SEED_*_PASSWORD` values | the Gemini key, the Qdrant key, the SQL `sa` password |
| `ai-service` | `GEMINI_API_KEY` (from `ai-service/.env`), `INTERNAL_API_KEY`, `QDRANT_API_KEY` | the JWT key, the context-token key (it only forwards a token), SQL and RabbitMQ logins |
| `ai-worker` | `QDRANT_API_KEY`, the RabbitMQ login | the Gemini key, `INTERNAL_API_KEY` (it has no `env_file`; `check-compose.py` asserts this), the JWT and context-token keys |
| `frontend` | nothing | every secret |
| `sqlserver`, `sqlserver-init` | `MSSQL_SA_PASSWORD` (the one-shot init job also gets `MSSQL_APP_PASSWORD`; it exits when the login exists) | the API signing keys |
| `qdrant`, `rabbitmq` | their own API key or default login | everything else |

The worker parses untrusted PDFs, so it is deliberately the container with the least. Its PDF parser runs again one level
down in a child process whose environment keeps only `PATH`-style variables (no keys, no broker login). The child is a
resource limit (a time and memory cap), not a security boundary (ADR-008).

Two limits worth knowing, both recorded as accepted: the API and the worker use **one shared RabbitMQ login** that is a
broker administrator (ADR-007), and `/internal/tools` is on the API's published port.

### Where to find it in the code

| What | Where |
|---|---|
| Containers, networks, ports, volumes, hardening | `docker-compose.yml` |
| The invariants above, checked | `scripts/check-compose.py` |
| nginx routes, limits and headers | `frontend/nginx.conf` |
| .NET API composition (middleware order, policies, rate limits) | `backend/src/DocuMind.Api/ApiComposition.cs`, `backend/src/DocuMind.Api/Program.cs` |
| AI service entry and the default-deny key middleware | `ai-service/app/main.py`, `ai-service/app/api/security.py` |
| Which adapters each process builds | `ai-service/app/chat_composition.py` (HTTP service), `ai-service/app/worker.py` (worker) |
| Worker settings without the Gemini or internal key | `ai-service/app/config.py` (`WorkerSettings`), `ai-service/worker.env.example` |
| SQL least-privilege login | `docker/sqlserver/init.sql` |

### Where the code differs from the spec

- The spec draws the AI service as reachable only from .NET. In the code .NET also receives calls from it
  (`/internal/tools/{name}`), over the same `ai` network.
- Spec 4.1 lists `ollama` and the dev ports; the code matches, plus the pinned `edge` subnet (`172.30.10.0/24`) used so
  the API can trust `X-Forwarded-For` only from nginx's fixed address.

---

## 2. Ingestion

```mermaid
sequenceDiagram
    autonumber
    actor W as Writer (Angular)
    participant N as nginx
    participant A as .NET API
    participant DB as SQL Server
    participant F as files-data volume
    participant MQ as RabbitMQ
    participant K as ai-worker
    participant X as PDF child process
    participant Q as Qdrant

    W->>N: POST /api/folders/{id}/documents, multipart
    N->>A: proxy (body cap 22 MB, per-address limit_conn and limit_req)
    A->>A: JWT and security stamp, upload rate limit per user (20 per minute, 3 in flight)
    A->>DB: CanWriteFolder (unreadable folder gives 404, read-only gives 403)
    A->>A: file name check, then the first bytes must be the PDF signature
    A->>F: stream to .incoming, count bytes against the 20 MB cap, compute SHA-256, move to folder/random.pdf
    A->>DB: one save: Document (Pending), OutboxMessage document.uploaded, audit row (ids and sizes only)
    A-->>W: 201 with the document summary (status Pending)

    loop every 2 seconds (OutboxDispatcherJob)
        A->>MQ: publish document.uploaded to documind.events (persistent, confirms, mandatory)
        A->>DB: mark the row published, Document becomes Processing
    end

    MQ->>K: queue documind.ingestion (prefetch 1)
    K->>F: read the file (read-only mount, path must stay inside the root, size cap)
    K->>K: SHA-256 must equal the message contentHash
    K->>X: PDF bytes on stdin (no secrets in its environment, killed after 60 s, 2 GiB cap on Linux)
    X-->>K: text per page
    K->>K: chunk: about 500 tokens, 15 percent overlap, page number kept
    K->>K: injection scan per chunk, then strip hidden tag characters
    K->>K: embed the chunks as passages (multilingual-e5-small, batches)
    K->>Q: upsert points, id = UUIDv5(documentId and chunkNo), payload has folderId and injectionSuspected
    K->>Q: delete chunks above the new count (a shorter re-run)
    K->>MQ: publish document.ingested (chunkCount, injectionFlags)
    MQ->>A: queue documind.api.status (IngestionStatusConsumer)
    A->>DB: Document becomes Ready with chunkCount and InjectionFlagged

    alt permanent failure (encrypted, no text, hash mismatch, too large)
        K->>MQ: publish document.failed (stable error code, fixed sentence)
        K->>MQ: dead-letter the message to documind.ingestion.dlq
    else transient failure (Qdrant or embedder unavailable)
        K->>MQ: republish with x-attempt plus one after 2 s, then 4 s
        K->>MQ: third failure: document.failed, then dead-letter
    end
```

Delete and reprocess use the same path: `document.deleted` makes the worker remove every point of the document;
reprocess publishes `document.uploaded` again and the idempotent point ids overwrite the old chunks.

### What the diagram shows

- **Outbox:** the upload, the outbox row and the audit row are saved by one `SaveChangesAsync`. A crash after the commit
  cannot lose the message; a crash between publishing and marking sends it twice, which the worker absorbs because the
  point ids are deterministic (ADR-007).
- **Attempts are counted by our own `x-attempt` header**, not by the broker, because RabbitMQ 4.3 no longer counts requeues
  of a `basic.nack`. `x-delivery-limit = 3` stays on the queues only as a backstop for crash loops.
- **Topology:** topic exchange `documind.events`, dead-letter exchange `documind.events.dlx`, quorum queues
  `documind.ingestion` (keys `document.uploaded`, `document.deleted`) and `documind.api.status` (keys `document.ingested`,
  `document.failed`), each with a `<name>.dlq`. Both the API and the worker declare the same names and arguments.
- **A stuck document:** a poison message that kills the worker ends in the dead-letter queue without a `document.failed`.
  A hosted sweeper in the API fails any document that has been Pending or Processing for 30 minutes
  (`Ingestion.TimedOut`); a writer can then reprocess it.
- **Errors carry codes, never text.** Neither `document.failed` nor the logs hold text from the document or an exception.
- **What has run:** a real RabbitMQ and a real Qdrant server ran in Docker for the first time on 2026-11-18 (a 26-check smoke test
  that uploaded a clean and an injection PDF through nginx and watched both reach Ready). The broker integration tests
  (`RabbitMq*`, `DocumentBrokerRoundTrip*`, Python `-m integration`) need a broker; PROGRESS.md records them running at M5 (0 skipped
  when a broker was reachable) and excluded from the M6 final run. Nothing in this section has run against the M6 or M7 code in Docker.

### Where to find it in the code

| Step | Where |
|---|---|
| Upload endpoint, size limit, rate-limit and folder filters | `backend/src/DocuMind.Api/Documents/DocumentsController.cs`, `backend/src/DocuMind.Api/Documents/UploadSizeLimit.cs` |
| Name and signature checks, outbox row, audit | `backend/src/DocuMind.Application/Documents/DocumentHandlers.cs`, `backend/src/DocuMind.Domain/Documents/` (`PdfSignature.cs`, `DocumentFileName.cs`) |
| File storage (random name, temp file, SHA-256) | `backend/src/DocuMind.Infrastructure/Documents/LocalFileStorage.cs` |
| Outbox dispatcher, stuck sweeper, purge (timers in the first file, logic in the second) | `backend/src/DocuMind.Infrastructure/Documents/DocumentBackgroundJobs.cs`, `backend/src/DocuMind.Application/Documents/IngestionServices.cs` |
| Broker topology, publisher, status consumer (.NET) | `backend/src/DocuMind.Infrastructure/Messaging/` |
| Status events applied to documents (retry policy, then `IngestionResultService`) | `backend/src/DocuMind.Application/Documents/StatusEventProcessor.cs`, `backend/src/DocuMind.Application/Documents/IngestionServices.cs` |
| Worker entry, consumer, retry policy | `ai-service/app/worker.py`, `ai-service/app/adapters/messaging/`, `ai-service/app/services/ingestion_handler.py` |
| Extract, chunk, scan, embed, upsert | `ai-service/app/services/ingestion_service.py`, `ai-service/app/core/chunking.py`, `ai-service/app/core/injection.py`, `ai-service/app/core/ids.py` |
| Sandboxed PDF parsing | `ai-service/app/adapters/extraction/` (`sandboxed.py`, `child.py`, `pypdf_extractor.py`) |
| Embeddings and the vector store | `ai-service/app/adapters/embeddings/local_e5.py`, `ai-service/app/adapters/vectorstore/qdrant_store.py` |
| Queue and routing names | `ai-service/app/core/topology.py` (Python), `backend/src/DocuMind.Infrastructure/Messaging/RabbitMqTopology.cs` (.NET) |

### Where the code differs from the spec

- `document.uploaded` also carries `fileName` (the Qdrant payload needs it and the worker has no database).
- `OutboxMessages` has a `NextAttemptAt` column and `Documents` a `rowversion`; neither is in spec 4.6.
- The PDF extractor is an adapter (`adapters/extraction`) so that `core/` and `services/` never import pypdf; the spec
  lists no such folder.
- Parsing runs in a killable child process, not in the worker process (spec 4.3 says only "pypdf").
- `sentence-transformers` and torch are an optional `embeddings` extra of the AI service project.

---

## 3. One chat turn

This is spec 5.1 as the code does it after M5 and M6. The numbered notes below the diagram say where the order differs
from the spec.

```mermaid
sequenceDiagram
    autonumber
    actor B as Browser (Angular)
    participant N as nginx
    participant A as .NET API
    participant DB as SQL Server
    participant P as AI service
    participant Q as Qdrant and e5 query embedding
    participant L as Gemini, then Ollama

    B->>N: POST /api/chats/{id}/messages, Bearer JWT, content
    N->>A: SSE route: no buffering, 64 KB body, 300 s read timeout
    A->>A: ChatRateLimitFilter first (20 per minute, 2 streams at once per user)
    A->>DB: JWT signature checked, token security stamp compared with the user's stamp
    A->>A: guard: authenticated, question 1 to 2000 characters
    A->>DB: the chat must be the caller's own (someone else's, even an Admin's, is 404)
    A->>DB: readable folders from the role and grants become allowedFolderIds (ids and names, at most 500)
    A->>DB: user context, memories, history summary and uncovered messages (at most 20)
    A->>A: allowedTools from the role, context token issued only if the role has tools
    A->>DB: save the user message BEFORE calling Python
    A->>P: POST /v1/chat with the request context, X-Internal-Api-Key, X-Correlation-Id
    P->>P: key middleware (default deny), then flags only: injection patterns, PII in the question
    P->>P: harmful request: fixed refusal, no model call (meta, token, done)
    P->>L: classify intent on the user's own words (small model, JSON schema)

    alt fixed-reply intents: identity, app_help, small_talk, out_of_scope, memory_update, or admin_query when no tool can be offered
        P-->>A: meta, token with a fixed text (output filter and PII masker still applied), done
    else a tool intent (file_lookup, document_summary, admin_query) and the caller has a token and an offered tool
        Note over P,A: tool loop, see section 4
    else document_question, or a tool intent whose loop fell back
        P->>L: use the follow-up rewrite, a standalone question (started together with the intent call, only when there is history, one quick attempt; ADR-023)
        P->>Q: embed the question, search with folderId in allowedFolderIds (a folder hint can only narrow)
        P->>P: each hit re-checked against allowedFolderIds and the score threshold
        alt no chunk reaches RETRIEVAL_SCORE_THRESHOLD
            P-->>A: meta (model none), token with the fixed not-found text, done (no LLM call)
        else chunks found
            P->>P: fit the token budget, build the prompt (system.v2, qa.v2, new canary, chunks inside documents tags)
            P->>L: stream the answer (main model), Gemini retried twice with backoff, then Ollama (circuit breaker per model)
            loop each piece of the answer
                L-->>P: text delta
                P->>P: output filter (images, HTML, links, unknown citation numbers, canary) then PII masker
                P-->>A: token event, settled text only
                A-->>B: token event
            end
            P->>P: at the end: canary leaked or no valid citation gives an error event
            P-->>A: citations (n, documentId, fileName, page)
            A->>DB: citation gate: each document must be Ready and in a folder the caller can read
            A-->>B: citations
            P-->>A: summary and memory events (kept by the API, never forwarded), then done
        end
    end

    A->>DB: ONE save: assistant message, audit row (ids, counts, flags, timings, no text), memory, summary
    A-->>B: done with messageId
    Note over B: an error after tokens means discard the streamed text and re-read the stored messages
```

### Notes on the order

1. **The user message is saved first and the assistant message last.** The audit row is written in the same save as the
   assistant message (`CompleteChatTurn`), so either both exist or neither. A client that disconnects cancels the upstream
   call; the turn is audited `chat.message_aborted` and no assistant message is stored.
2. **Filtering happens before the model sees text.** The folder list comes from SQL (step 7) and is applied as a Qdrant
   filter and checked again on every returned hit. With an empty list the retrieval code returns nothing without embedding
   or searching (`core/retrieval.py`). The model is never asked who may read what.
3. **Questions are flagged, not refused,** when they match injection patterns or contain PII; only a harmful request is
   refused (a short deterministic pattern list, best effort). The flags travel in `done` and end up in the audit row.
4. **Fallback behaviour:** only before the first token is a failed Gemini call retried (twice, with backoff) and then sent
   to Ollama (`fallbackUsed = true`). After the first token nothing is switched. A Gemini safety block becomes a polite
   refusal and is never sent to Ollama. The four internal steps (intent, rewrite, history summary, tool choice) get one
   quick attempt and no Ollama, whatever the routing table says; on failure the turn goes on without them.
5. **Streaming relay:** .NET forwards `meta`, `token`, `citations`, `tool` (plain names only) and `error`, and adds
   `messageId` to `done`. The `memory` and `summary` events are consumed by .NET and never reach the browser. Relayed error
   text is fixed text chosen from the error code, never the AI service's own words.
6. **What the .NET citation gate is:** the primary control is the filter before retrieval. The gate in .NET fires only
   when the vector store's payload and SQL disagree. It is preventive for the citation list, the stored message and the
   replayed history, and only detective for text already streamed (ADR-011).
7. **Audit stays text-free.** The audit row holds ids, counts, flags and timings; PII reaches it only as the flags
   `input_pii_detected` and `answer_pii_masked` (ADR-012, ADR-018). The question and the answer are in `ChatMessages`,
   which only the chat's owner can read.
8. **The `done` event carries the guardrail flags** (a field the spec does not list) and the `memory` and `summary` events
   are not in the spec's event list (ADR-017).

The real Gemini model has run the intent, rewrite, summary and tool-choice schemas and several full turns (M5, M6 close-out),
but on the final M5 code only about half of the checks ran because the free-tier quota ran out, and the answer step with
the tool prompt and the Ollama fallback under a failing model were not run against real models. The retrieval threshold
(0.78) was a starting value; the M7 evaluation measured it with a sweep (ADR-021 and the sweep table there).

### Where to find it in the code

| Step | Where |
|---|---|
| Chat endpoints, rate-limit filter | `backend/src/DocuMind.Api/Chats/ChatsController.cs`, `backend/src/DocuMind.Api/Security/PerUserRateLimit.cs` |
| Validation, guard decorator | `backend/src/DocuMind.Application/Chats/ChatValidators.cs`, `backend/src/DocuMind.Application/Abstractions/Pipeline/` |
| Context, folders, memories, history, token | `backend/src/DocuMind.Application/Chats/ChatTurnHandlers.cs` (`StartChatTurn`) |
| Relay, citation gate, settle | `backend/src/DocuMind.Application/Chats/ChatStreamProcessor.cs`, `backend/src/DocuMind.Application/Chats/SendChatMessageHandler.cs` |
| Call to Python, stream limits | `backend/src/DocuMind.Infrastructure/Chats/HttpAiChatClient.cs` |
| `POST /v1/chat` and SSE writer | `ai-service/app/api/chat.py`, `ai-service/app/core/chat_models.py` |
| The turn itself | `ai-service/app/services/chat_orchestrator.py` |
| Intent, rewrite, summary, memory rules | `ai-service/app/core/intent.py`, `rewrite.py`, `summary.py`, `memory_rules.py` |
| Retrieval and the folder re-check | `ai-service/app/core/retrieval.py`, `ai-service/app/adapters/vectorstore/qdrant_store.py` |
| Budget, prompts, canary | `ai-service/app/core/context_budget.py`, `ai-service/app/core/prompt_builder.py`, `ai-service/app/prompts/*.j2` |
| Fallback and breaker, routing | `ai-service/app/adapters/llm/resilient.py`, `ai-service/app/core/routing.py`, `ai-service/app/adapters/llm/gemini.py`, `ollama.py` |
| Output filter, citations, PII masker | `ai-service/app/core/output_filter.py`, `citations.py`, `pii.py`, `ai-service/app/adapters/pii/presidio_detector.py` |
| Browser side | `frontend/src/app/features/chat/data-access/chat-stream.service.ts`, `chat.store.ts`, `frontend/src/app/shared/markdown/` |
| nginx SSE location | `frontend/nginx.conf` |

---

## 4. The tool call path

Tools are read-only. There are five: `list_my_folders`, `search_files`, `get_document_info`, `summarize_document` and the
Admin-only `get_audit_stats`. The loop runs only for the intents `file_lookup`, `document_summary` and `admin_query`
(pools: `file_lookup` uses `list_my_folders`, `search_files`, `get_document_info`; `document_summary` uses `search_files`,
`summarize_document`; `admin_query` uses `get_audit_stats`).

```mermaid
sequenceDiagram
    autonumber
    participant A as .NET API (chat)
    participant P as AI service (tool loop)
    participant L as Small model
    participant T as .NET /internal/tools
    participant DB as SQL Server
    participant Q as Qdrant

    Note over A: StartChatTurn issues a context token: HS256, own key, audience documind-tools, claims sub chat jti iat exp, at most 120 s, no role
    A->>P: request context with allowedTools (from the role) and the context token
    P->>P: offered tools = the intent's pool, intersected with allowedTools (get_audit_stats only for an Admin)

    loop at most 3 iterations
        P->>L: tool choice, JSON schema, the tool field is an enum of the offered tools only
        L-->>P: tool and arguments, or no tool
        P->>P: validate: offered, known fields only, ids are GUIDs, text length capped
        P-->>A: tool event running (forwarded to the browser)
        P->>T: POST /internal/tools/name, X-Internal-Api-Key, X-Context-Token, body arguments (10 s limit)
        T->>T: ToolContext scheme: key compared in constant time, token signature, audience, expiry
        T->>DB: user must exist and not be locked, chat must belong to the user
        T->>T: per-token call counter (5 calls, refused ones count), role table with the role read from SQL now
        T->>T: arguments read strictly, then the tool's validator, then run with an 8 s limit
        T->>DB: read-only query that applies the same folder rules as the REST API
        T->>DB: one audit row for the call (tool, outcome, duration, argument shape, no typed text)
        T-->>P: 200 status ok and result, or 401, 403, 422, 429, 504
        P-->>A: tool event ok, denied or error
    end

    alt summarize_document resolved a Ready document
        P->>Q: read that document's chunks: documentId AND folderId in allowedFolderIds
        P->>P: continue with the normal summary prompt, citations and output filter
    else at least one call succeeded
        P->>P: answer from the fenced, untrusted tool results (main model, same output filter and PII masker, no citation required)
    else nothing usable
        P->>P: fall back to the document path of section 3
    end
```

### What the diagram shows

- **Two gates, both server side.** The AI service offers only the tools in `allowedTools`; a tool that was not offered is
  not in the prompt or the schema enum, and a reply naming it is refused without a call. .NET then re-derives the allowed
  set from the user's **current role in SQL on every call** and answers 403 `tool_not_allowed` for an unknown tool and for
  a tool outside the role alike. `get_audit_stats` also carries a role attribute in the request pipeline, so there are four
  layers.
- **The token says who and where, not what.** It carries no role, so a role change, a lock or a revoked grant applies to the
  next call, not after two minutes. The one exception: the chunk read of `summarize_document` uses the folder list taken at
  the start of the turn, the same window as any answer.
- **`summarize_document` is a two-service read.** .NET only authorises and resolves the document (id, name, folder, whether
  it is Ready). No document text passes through .NET. The AI service reads the chunks from Qdrant under the same folder
  filter as search, plus the document id, and re-checks every returned chunk.
- **Tool results are untrusted text.** They are cut, angle brackets defused, `[` and `]` replaced, fenced in
  `<tool_results>` and declared data in the prompt. Tool results contain metadata only: names, ids, status, counts.
- **The token never appears** in a prompt, a log line, an event, an audit row or `ToString()` output. nginx does not proxy
  `/internal`.
- **Failure never makes the turn worse than M5:** a failure on the first iteration (no tool chosen, bad JSON, an error, a
  timeout) goes to the M5 path for that intent. `admin_query` from a non-Admin never enters the loop and gets a fixed reply.
- **Not run against a real stack:** the whole path in Docker (nginx, the real API and database) was not run; the real Gemini
  model ran only the tool-choice step against a fake executor (M6 close-out). The tool tests in
  `frontend/e2e/tools.spec.ts` were written and type-checked but never executed.

### Where to find it in the code

| Step | Where |
|---|---|
| Token issue and validation | `backend/src/DocuMind.Infrastructure/Tools/ContextTokenService.cs`, `backend/src/DocuMind.Application/Contracts/Tools/IContextTokens.cs` |
| Role table and caps | `backend/src/DocuMind.Domain/Contracts/Tools/ToolCatalog.cs` |
| Endpoint and its own authentication scheme | `backend/src/DocuMind.Api/Tools/InternalToolsController.cs`, `backend/src/DocuMind.Api/Tools/ToolContextAuthentication.cs` |
| One call: cap, role, arguments, timeout, audit | `backend/src/DocuMind.Application/Tools/ExecuteToolCommandHandler.cs`, `InMemoryToolCallLimiter.cs`, `ToolArguments.cs` |
| The five tools | `backend/src/DocuMind.Application/Tools/ToolHandlers.cs` |
| Tool loop and choice schema | `ai-service/app/core/tool_loop.py`, `ai-service/app/core/tools.py`, `ai-service/app/prompts/tool_choice.v1.j2` |
| What a loop outcome means for the turn | `ai-service/app/services/tool_turn.py` |
| HTTP executor (fixed paths, no redirects) | `ai-service/app/adapters/tools/http_executor.py` |
| Chunk read for `summarize_document` | `ai-service/app/core/retrieval.py` (`read_document`), `ai-service/app/adapters/vectorstore/qdrant_store.py` (`document_chunks`) |

### Where the code differs from the spec

- **Tool choice is a JSON-schema call to the small model, not native Gemini function calling** (ADR-019 point 8). The spec
  says "function calling with a JSON schema"; the JSON-schema part is implemented, the provider-native part is not.
- **The audit row records arguments as their shape** (a string as its length only), not the arguments (ADR-019 point 6).
  This departs from the wording of spec 5.2 and awaits the owner's confirmation.
- **The same shared secret authenticates both directions** between the two services (ADR-019 point 7, awaiting
  confirmation). The context token has its own key.
- Limits: Python allows 3 iterations and 10 s per call (the spec's numbers); .NET adds a per-token cap of 5 calls and its own 8 s limit.

---

## 5. The permission model

| Role | No grant | Read grant | Write grant |
|---|---|---|---|
| Admin | read and write | read and write | read and write |
| Manager | nothing | read | read and write |
| Viewer | nothing | read | read (a Write grant to a Viewer is refused with 400 when set, and never gives write) |

`FolderAccessPolicy.Evaluate(role, grant)` is the only place that decides (ADR-003). An unreadable folder is a **404**,
identical to one that does not exist, so folder ids cannot be probed; a readable folder without write access is a 403.
Grants are replaced as a set; an empty list removes everyone, a missing list is a 400.

```mermaid
flowchart TB
    subgraph net[".NET API: source of truth"]
        policy["FolderAccessPolicy.Evaluate(role, grant)<br/>deny by default"]
        rest["REST endpoints<br/>CanReadFolder and CanWriteFolder policies<br/>404 if unreadable, 403 if read-only"]
        start["StartChatTurn<br/>readable folders become allowedFolderIds<br/>role becomes allowedTools"]
        toolgate["Tool endpoint<br/>role, lock state and chat ownership<br/>re-read from SQL on every call"]
        gate["Citation gate<br/>every cited documentId must be Ready<br/>and in a folder the caller can read"]
    end

    subgraph py["AI service: applies the list"]
        retr["retrieve()<br/>empty list means no embedding, no search, no chunks"]
        qf["Qdrant filter<br/>folderId in allowedFolderIds"]
        recheck["Every hit re-checked<br/>payload folderId in allowedFolderIds<br/>and score at or above the threshold, else dropped"]
        docread["read_document for summarize_document<br/>documentId AND folderId filter"]
        llm["The LLM receives only the surviving chunks"]
    end

    policy --> rest
    policy --> start
    policy --> toolgate
    start -->|"allowedFolderIds, allowedTools in the request"| retr
    retr --> qf --> recheck --> llm
    toolgate -->|"document id resolved for an authorised caller"| docread
    docread --> llm
    llm -->|"citations event"| gate
```

### What the diagram shows

- **Three independent enforcement points for reading text out of Qdrant, one after the other:** the `folderId` filter in
  the Qdrant query, the re-check of every returned hit in `core/retrieval.py`, and the .NET citation gate. A hit outside the
  list is dropped and the turn is flagged `retrieval_filter_violation`.
- **The classifier and the folder hint cannot widen access.** The folder hint is matched, as a whole word, against the
  names of folders already in `allowedFolderIds`; no match keeps the full list (a property test pins "always a subset").
- **The empty list means nothing, never everything.** The "my folders" query starts from the caller's grants; the retrieval
  code returns early; both vector stores return nothing for an empty list.
- **Access changes apply on the next request** (grants and role are read per request; changing a role also rotates the
  security stamp so existing access tokens stop working).
- **A user who can read more than 500 folders is sent the first 500** (ordered by id); access only ever narrows, and the
  turn is flagged `allowed_folders_truncated`.
- **Known limits, accepted and recorded:** a chat's stored messages and summary stay readable by its owner after a folder
  grant is revoked (the permission model covers retrieval, not history); a leftover Write grant revives when a user is
  promoted back to Manager (ADR-003); the citation gate is detective for text already streamed (ADR-011); only Ready
  documents can be cited, so while a document is being reprocessed an answer whose best chunk is from it is blocked.
- **Angular** has guards, `canMatch` on the admin routes and the `has-role` directive. They are for usability only; the e2e
  test shows the API itself answering 403 to a Viewer.

### Where to find it in the code

| What | Where |
|---|---|
| The rule table | `backend/src/DocuMind.Domain/Folders/FolderAccessPolicy.cs`, `FolderAccessLevel.cs`, `FolderGrant.cs` |
| Policies and the resource handler | `backend/src/DocuMind.Api/Security/Policies.cs`, `backend/src/DocuMind.Api/Security/FolderAccessAuthorization.cs` |
| Readable-folder queries | `backend/src/DocuMind.Application/Folders/FolderCatalog.cs`, `backend/src/DocuMind.Application/Folders/FolderHandlers.cs` |
| Per-handler role declarations | `backend/src/DocuMind.Application/Abstractions/Security/RequiresRoleAttributes.cs`, `backend/src/DocuMind.Application/Abstractions/Pipeline/` |
| Citation gate | `backend/src/DocuMind.Application/Chats/ChatStreamProcessor.cs`, `backend/src/DocuMind.Application/Documents/IngestionServices.cs` (`DocumentCatalog`) |
| Retrieval filter and re-check | `ai-service/app/core/retrieval.py`, `ai-service/app/adapters/vectorstore/qdrant_store.py`, `ai-service/app/adapters/vectorstore/in_memory.py` |
| Folder hint | `ai-service/app/core/intent.py` (`resolve_folder_hint`) |
| Guards and `has-role` | `frontend/src/app/core/auth/guards.ts`, `frontend/src/app/shared/directives/has-role.directive.ts` |
| Access tests | `backend/tests/DocuMind.Api.IntegrationTests/`, `ai-service/tests/` |

### Where the code differs from the spec

- The spec names the type `FolderPermission`; the code calls it `FolderGrant` (an analyzer reserves the suffix); the table is
  still `FolderPermissions`.
- Admin has implicit access to every folder (the spec does not say; ADR-003). Effective write needs the Manager role and a
  Write grant, evaluated at request time.
- The spec's "Qdrant payload index on `folderId`" is ensured each time the worker writes chunks (it is also created with the collection).

---

## 6. Authentication and session

```mermaid
sequenceDiagram
    autonumber
    actor B as Browser (Angular)
    participant A as .NET API
    participant DB as SQL Server

    Note over B,A: Sign in
    B->>A: POST /api/auth/login (limit 10 per minute per client address)
    A->>A: locked account refused at once (a dummy hash is burned), else password hash verified outside the per-account gate
    A->>DB: take a turn on the account, re-read the lock, then reset the counter or count the failure (5 failures lock for 15 minutes)
    A->>DB: new refresh token: SHA-256 hash stored, new family
    A-->>B: 200 body with the access JWT (HS256, 15 minutes)
    A-->>B: Set-Cookie documind_refresh (HttpOnly, Secure, SameSite Strict, Path /api/auth, 7 days)
    Note over B: the JWT lives in memory only (TokenStore), never in a storage or a URL

    Note over B,A: Every request
    B->>A: Authorization Bearer JWT
    A->>DB: signature, issuer, audience, lifetime, then the sstamp fingerprint is compared with the user's current security stamp

    Note over B,A: Refresh, on a 401 or after a page reload
    B->>A: POST /api/auth/refresh with the cookie (one request at a time, Web Lock across tabs)
    A->>A: Origin must be the API's own origin or an allowed origin
    alt token is live
        A->>DB: rotate: new token in the same family, old one marked replaced (rowversion, the loser of a race gets 409)
        A-->>B: new access JWT and a new cookie
    else a replaced token is presented again
        A->>DB: revoke the whole family, audit auth.token_reuse_detected
        A-->>B: 401 and the cookie is cleared
    else the family is older than 30 days
        A->>DB: revoke the family
        A-->>B: 401, sign in again
    end

    Note over B,A: Sign out and role changes
    B->>A: POST /api/auth/logout with the cookie
    A->>DB: revoke the family, delete the cookie
    Note over A,DB: changing a user's role rotates the security stamp and revokes their refresh tokens, so their old JWT fails on its next use
```

### What the diagram shows

- **Lock-out stops password sign-in only.** It does not stop refresh and does not end a live session; otherwise anyone who
  knows an e-mail could keep that user signed out. The cost is a known trade-off: someone who knows an e-mail can keep
  password sign-in locked for it (five requests per 15 minutes). There is **no Admin unlock, password reset, deactivate or
  revoke-sessions** yet; the break-glass is an SQL statement in ADR-002.
- **Failures do not reveal whether an e-mail exists.** Unknown e-mail, wrong password and locked account return the same 401
  and each spends one password hash. A small timing residual (about 10 to 16 ms on an idle machine) is measured and accepted
  (ADR-002).
- **At most five guesses get an answer per lock cycle per API process**, however many requests arrive together (the per-account
  gate is in process, so several API instances could allow a few more).
- **The browser side (ADR-013):** the token is only in memory; a reload restores the session by calling refresh once before the
  first navigation; refreshes share one in-flight request; a 409 is retried once; a request made under one sign-in is never
  replayed with the next user's token (an epoch counter); the bearer goes only to this app's own `/api/` URLs.
- **Not covered:** a sign-out is not broadcast to other tabs. An access token stays valid for up to 15 minutes after sign-out
  (it is stateless); the security stamp ends it earlier only when a role changes.
- **What has run:** the API-level behaviour ran on LocalDB (integration tests); the browser flow ran in Playwright against
  the dev server and, in M4b and M5, against Docker and nginx.

### Where to find it in the code

| What | Where |
|---|---|
| Endpoints, cookie options, origin check | `backend/src/DocuMind.Api/Identity/AuthController.cs`, `backend/src/DocuMind.Api/Security/HeadersAndOrigin.cs` |
| Login, refresh, logout use cases | `backend/src/DocuMind.Application/Identity/LoginCommandHandler.cs`, `RefreshCommandHandler.cs`, `LogoutCommandHandler.cs` |
| Token service, hashing, the attempt gate | `backend/src/DocuMind.Infrastructure/Identity/JwtAccessTokenService.cs`, `LoginAttemptGate.cs`, `DummyPasswordHash.cs`, `UserAccountService.cs` |
| Per-request security-stamp check | `backend/src/DocuMind.Infrastructure/Identity/SessionValidator.cs`, `backend/src/DocuMind.Api/Security/BearerSetup.cs` |
| Refresh token entity and secret | `backend/src/DocuMind.Domain/Identity/RefreshToken.cs`, `RefreshTokenSecret.cs` |
| Rate limits | `backend/src/DocuMind.Api/Security/RateLimiting.cs` |
| Angular session, token store, interceptor, guards | `frontend/src/app/core/auth/auth-session.ts`, `token-store.ts`, `guards.ts`, `frontend/src/app/core/http/auth.interceptor.ts` |
| Decisions | `docs/adr/002-authentication-tokens-and-sessions.md`, `docs/adr/004-tls-cookies-and-api-security-headers.md`, `docs/adr/013-browser-session-http-and-guards.md` |

### Where the code differs from the spec

- Spec component 13 says "lockout after 5 tries" and "reusing an old refresh token revokes the whole family": both are
  implemented. Added beyond the spec: an absolute session cap (30 days), the per-request security-stamp check, the
  per-account attempt gate and the Origin check on the cookie endpoints.
- The spec lists `GET /api/me`; it exists.
- The cookie is `Secure` always, including on `http://localhost` (browsers accept it there).

---

## 7. Where the code differs from the spec

| # | Spec | Code | Where |
|---|---|---|---|
| 1 | 5.1 steps 6 and 7: rewrite the follow-up, then classify the intent | The intent is classified on the user's own words. The follow-up rewrite starts at the same moment (only when there is history) and is used only by the three document intents; any other turn cancels it | `chat_orchestrator.py`, ADR-017 point 1, ADR-023 |
| 2 | 5.1 step 3: input checks on injection patterns and PII | Injection patterns and PII in a question only set flags; they never refuse. Only the harmful-input list refuses | `core/guardrails.py`, ADR-011 point 6, ADR-018 point 6 |
| 3 | Component 19 and 5.1: audit holds the question and the answer, PII masked | The audit row holds ids, counts, flags and timings, never text. Tool arguments are recorded as their shape. Awaiting the owner's confirmation | ADR-012, ADR-018 point 10, ADR-019 point 6 |
| 4 | 5.2: function calling with a JSON schema | A JSON-schema call to the small model; no provider-native function calling | ADR-019 point 8 |
| 5 | 4.5: SSE events `meta`, `token`, `tool`, `citations`, `done`, `error` | Python also sends `memory` and `summary` (consumed by .NET, not forwarded); `done` carries `guardrailFlags` and .NET adds `messageId` | `chat_models.py`, `ChatStreamProcessor.cs` |
| 6 | 4.5: `document.uploaded` payload | Also carries `fileName`; attempts are counted by the `x-attempt` header, not by the broker | ADR-007 |
| 7 | 4.3: `adapters/tools/dotnet_tools_client.py`, `adapters/llm/{base,gemini,ollama,fake}.py` | The tool client is `adapters/tools/http_executor.py`; `adapters/llm/resilient.py` (retry, fallback, breaker), `adapters/extraction/` and `adapters/pii/` exist and are not in the spec | `ai-service/app/adapters/` |
| 8 | 4.2 calls the Api layer "endpoints" | MVC controllers, not Minimal APIs (same URLs, bodies and status codes) | ADR-009 |
| 9 | 7: the Python service is reachable only from the .NET API | True for inbound traffic, but the AI service also calls back into .NET at `/internal/tools/{name}` | section 1 |
| 10 | 5.3: `system.v1.j2`, `qa.v1.j2`, `rewrite` | The versions are `system.v2`, `qa.v2`, `rewrite.v2`, plus `intent.v1`, `summarize.v1`, `history_summary.v1`, `system_tools.v1`, `tool_choice.v1`, `tools_answer.v1`; the version is stored with each message | `ai-service/app/prompts/` |
| 11 | 6 component 3: `FolderPermission` | `FolderGrant` in code, `FolderPermissions` as the table name | ADR-003 |
| 12 | 3: Angular 20 or later | Angular 22 | `PROGRESS.md` |
| 13 | 4.4: Angular Testing Library | Not used; plain `TestBed` and Vitest | `PROGRESS.md` |
| 14 | 6 component 20: DeepEval with `eval/dataset.jsonl`, `run_eval.py`, `thresholds.yaml` | All three exist, plus a corpus, a runner and a report. DeepEval 4.3.6 is installed on top of the lock from a hash-pinned file, not from `uv.lock`; the judge is DeepEval's faithfulness and answer-relevancy metrics driven through our own LLM port; the real pipeline runs without Docker | `ai-service/eval/`, ADR-021 |
| 15 | 3: Microsoft.Extensions.Http.Resilience | Not used. `HttpAiChatClient` sets its own connect, idle and whole-turn timeouts and does not retry the chat call (a retry after streaming began would repeat words the user already read); the AI service retries and falls back inside itself | `HttpAiChatClient.cs`, ADR-010 |

Anything not listed here matches the spec as far as this document's reading of the code goes. The things the code does that
the spec does not mention at all (the outbox `NextAttemptAt`, the per-account login gate, the per-token tool-call cap, the
circuit breaker's per-model state) are in the ADRs.
