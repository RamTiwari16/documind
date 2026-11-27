# ADR-019: Read-only tools, the context token and the internal tool endpoint

- Status: Accepted (M6; points 6 and 7 are **awaiting the owner's confirmation**)
- Date: 2026-11-26
- Milestone: M6

## Context

Spec component 9 and section 5.2 let the assistant look things up with tools, and the AI service is the one that talks to the model. So for the first time the
AI service has to call back into .NET (`POST /internal/tools/{name}`), and the model's choices (untrusted text) end up as arguments of a call into the
permission-owning service. The rules that must still hold: the LLM never decides access (spec 2, rule 4), tools are read-only, and every call is audited.

## Decision

1. **Five read-only tools** (`list_my_folders`, `search_files`, `get_document_info`, `summarize_document`, and the Admin-only `get_audit_stats`). They return
   **metadata only** (names, ids, status, counts, aggregates), never document text, storage paths, an uploader or an e-mail. Which tools a role has is one table
   (`ToolCatalog`): Admin all five, Manager and Viewer the four without `get_audit_stats`.
2. **Two gates, both server-side.** The AI service offers only `allowedTools` (a tool that is not offered is not in the prompt and not in the schema enum; a reply naming
   one is rejected without any call). .NET re-derives the allowed set from the user's **current role in the database on every call** and answers 403 `tool_not_allowed` for an
   unknown tool and for a tool outside the role alike. `get_audit_stats` also carries `[RequiresRole(Admin)]` in the request pipeline, so there are four layers.
3. **The context token says who asked and in which chat, not what they may do.** HS256 JWT with its own signing key (at least 32 characters, different from the user JWT key
   and from the internal API key: the host refuses to start otherwise), its own audience (`documind-tools`), no clock skew, lifetime at most 120 seconds (validated on issue and
   again on validation), claims `sub`, `chat`, `jti`, `iat`, `exp`. It carries no role and no e-mail. The user must still exist and not be locked and the chat must be the user's
   own on every call, so a role change, a lock or a revoked folder grant applies to the next call, not after two minutes (the one exception is the chunk read of `summarize_document`, which uses the folder list taken at the start of the turn, the same window as any answer). Python only forwards the token; it is never in a prompt,
   a log line, an event, an audit row or `ToString()` output.
4. **The endpoint authenticates with its own scheme** (`ToolContext`): `X-Internal-Api-Key` (compared in constant time) plus `X-Context-Token`. The user-bearer scheme is never
   used and a user access token gets 401 there. Every authentication failure is the same plain 401. The body is at most 4 KB with strict arguments (unknown or repeated keys are
   422). The route is hidden from the public OpenAPI file, nginx proxies only `/api/` (so `/internal` is not reachable through it) and `scripts/check-compose.py` asserts that.
5. **Limits.** Python runs at most 3 iterations, one tool call each, 10 s per call. .NET refuses the sixth call of one token (`Tools:MaxCallsPerToken`, refused calls count), its own tool
   limit is `Tools:ToolTimeoutSeconds` (default 8, shorter than Python's 10 so a 504 is what Python normally sees), results are capped (50 folders, 10 files, 10 flags, strings cut at 200 characters).
6. **Audit: arguments are recorded as shape, not text. (This departs from the wording of spec 5.2, "arguments".)** Every call writes one row in .NET (so a cut stream or a misbehaving AI
   service cannot hide a call): `tool.called`, `tool.denied` or `tool.failed`, with the tool name, outcome, duration, ids and dates as given, and every string argument as its length only
   (`{"nameQuery":12}`). The reason is ADR-012 and ADR-018 point 10: the audit table is readable by every Admin and must stay free of typed text. The chat's own row gets the tool names and last
   statuses from the `tool` events. **Awaiting the owner's confirmation.**
7. **One shared secret in both directions.** The spec names "the internal API key" for the AI service and the context token for tools, so the same secret authenticates the two services in both
   directions and the context token proves the user. Worker containers still never receive it (asserted in `check-compose.py`).
8. **Tool choice is a JSON-schema call, not native function calling** (spec 5.2 "function calling with a JSON schema" and component 12 "tool choice uses JSON-schema output"). It reuses the structured-output
   path of M5, so Gemini, Ollama and the fake behave the same. The tool name is an enum of the offered tools, all argument fields are strings that are empty when unused (the Gemini schema subset has no null).
9. **Tool results are untrusted text** (a file can be named to hijack the model): cut, angle brackets defused, `[` and `]` replaced, fenced in `<tool_results>` and declared data in the answer prompt. The answer passes the
   same output filter (links, images, HTML, canary) and PII masker as every answer. A tool answer cites no chunk, so `require_citation` is off for it; `summarize_document` only authorises and resolves in .NET and the AI service then
   reads that document's chunks inside the same folder filter as search (document id and `allowedFolderIds`, re-checked on every returned chunk), with normal citations.
10. **The loop never makes M5 worse.** A first-iteration failure of any kind (no tool chosen, invalid reply, an error, a timeout) goes to the M5 path for that intent. `admin_query` for a non-Admin never enters the loop.

## Consequences

- A tool turn costs one more small-model call per iteration (up to 3) plus the answer; with the free Gemini quota that matters. The `tool` events keep the relay's idle timer alive (the relay default is now 5 minutes).
- The per-token call counter lives in the API process: with several API instances a token would get N times the cap. Accepted for one instance.
- `tool_limit_reached` means the cap of three calls was reached, not that the model wanted a fourth.
- `summarize_document` summarises the beginning of a long document (the first `summary_top_k` chunks).
- The context token is valid for 120 seconds; with a slow local small model a long loop can outlive it, after which the next call is refused with 401 (fail closed).

## Accepted findings of the security review (none is a data-access path)

- `/internal/tools` is reachable on the API's own published port on the host (`127.0.0.1:5080` in compose); it still needs the key and a valid token. A second, internal-only listener is a possible later hardening.
- Tool responses carry no `Cache-Control: no-store` (the header is added under `/api` only); the route is server to server.
- A 413 (body over 4 KB) is returned before the per-token counter and before the audit row; Kestrel stops reading at 4 KB.

## Alternatives considered

- **Native Gemini function calling:** a second code path per provider and no benefit for a loop of at most three read-only calls.
- **A role claim in the context token:** a stale role would outlive a role change by up to two minutes; the database read per call is cheap.
- **A second shared key for the tool route:** more secrets to rotate for no gain: the key only proves "the AI service".
- **Audit with the typed arguments (masked):** see ADR-018 point 10; masked text would look safe without being safe.
