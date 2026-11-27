# ADR-010: Chat streaming and persistence

- Status: Accepted
- Date: 2026-11-13
- Milestone: M3

## Context

A question is answered by the Python AI service as a stream (SSE) and relayed by the .NET API to the browser. The .NET side must
save the user message before calling Python and the assistant message plus the audit row after the stream ends (spec 4.5), keep
the existing guarantees (every handler declares who may run it and has a validator, ADR-006; folder access, ADR-003), and cope with a
client that disconnects, an upstream that dies half way and an upstream that misbehaves. The decorator pipeline of ADR-006 only knows
`ICommandHandler`/`IQueryHandler`, which return one `Result`, not a stream.

## Decision

1. **Two commands around a processor.** `StartChatTurn` (command) checks ownership and limits, loads the caller's context, saves the
   user message and returns the request for Python. `ChatStreamProcessor` (Application) consumes `IAiChatClient.StreamAsync` and yields
   processed events. `CompleteChatTurn` (command) saves the assistant message and the audit row in one `SaveChangesAsync`. The
   controller only writes SSE; it holds no rule.
2. **A stream handler shape goes through the same guard.** `IStreamHandler` is wrapped by the same authentication and validation
   decorator; a structural test fails if a stream handler is registered without it (the ADR-006 test, extended).
3. **The upstream call is outside any resilience pipeline.** It uses `HttpCompletionOption.ResponseHeadersRead` and no retry or total
   timeout (retrying after bytes were sent would repeat a half-answered question). A failure before the first byte is a ProblemDetails
   502 (`Chat.AiUnavailable`) and no SSE byte has been written; after that a failure is an `error` event. The stream is bounded three
   ways, because only the idle timer would let a faulty or compromised upstream hold a request and memory for ever: silence
   (`AiService:StreamIdleTimeout`, default **5 minutes**, raised from 4 in M6), volume (`MaxStreamBytes` 1 MiB and `MaxEvents` 10,000 per turn) and total
   time (`MaxTurnDuration`, default 10 minutes). The idle default is derived from the AI service's worst case before its first
   event: rewrite timeout 10 s + 5 s search allowance + 3 Gemini attempts of 30 s + 3 s backoff + Ollama 120 s = 228 s when this was written (M3); M5 and M6 added steps, so it is now 238 s with tools off and 248 s with tools on (`Settings.worst_case_first_token_seconds`,
   asserted by a Python test; ADR-019), so the Ollama fallback can finish before .NET gives up. Raise it if those Python settings are raised.
4. **Events.** The contract is the one in `docs/plan/M3.md`. .NET forwards `meta`, `token`, `citations`, `error` and adds `messageId`
   to `done`. After streamed tokens, an `error` means the client must discard them: .NET stores the fixed fallback message instead.
5. **Abort and failure.** A client that disconnects cancels the upstream call; the turn is audited `chat.message_aborted` and no
   assistant message is stored (the user message stays). A stream that ends with neither `done` nor `error` is an upstream failure.
   Cancellation is not logged as an error (ADR-006).
6. **Chats are private.** A chat is visible to its owner only; another user's chat id, an Admin's included, is a 404 identical to an
   unknown id. The audit log is the Admin's oversight tool, not the chat content.
7. **Limits.** Messages per user per minute (`RateLimiting:ChatPerMinute`) and concurrent streams per user
   (`RateLimiting:ChatConcurrentPerUser`) are resource filters keyed on the token's `sub`, sharing code with the upload limits; a
   request refused by the concurrency cap does not spend a per-minute permit. Question length is validated (max 2,000 characters,
   and not empty once invisible format and control characters are removed, 400 `Validation.Failed`) before any upstream call.
   Creating chats is capped per user (`Chats:MaxPerUser`, default 500, 409 `Chat.LimitReached`); nothing is deleted automatically.
   `POST /api/chats` answers 201 with the body and no `Location` (the spec has no `GET /api/chats/{id}`).
8. **Context for Python** is built only from server-side facts: the caller's readable folder ids (new contract `IReadableFolders`;
   none means an empty list, which Python treats as "nothing", never "everything"), the user's name, role, department and language,
   and the last 6 messages of this chat. No token, key or password is ever in it.

## Consequences

- The controller for the turn is small, and the whole turn is testable without HTTP by faking `IAiChatClient`.
- A turn that is cut half way costs the user a re-ask; the message is not resumed.
- An upstream that never sends `done` is detected when its connection closes or one of the three bounds above trips; the AI service
  has its own per-call timeouts (`LLM_TIMEOUT_SECONDS`, `OLLAMA_TIMEOUT_SECONDS`, `LLM_REWRITE_TIMEOUT_SECONDS`).
- The relay forwards only what it can vouch for: error messages are fixed text chosen from the known error code, never the upstream
  text, and `meta` strings are allow-listed.
- A user who can read more than 500 folders is sent only the first 500 (by id): access only ever narrows, and the turn is audited with
  the flag `allowed_folders_truncated`.

## Alternatives considered

- **One handler that returns `IAsyncEnumerable` and does everything**: simpler, but it would bypass the guard decorator and mix the
  persistence rules into the stream.
- **Buffer the whole answer in .NET and send it at the end**: easy to validate, but it removes streaming, the point of the feature.
- **Save the assistant message as the tokens arrive**: gives a resumable stream, but half-written rows, extra writes per token and
  a harder audit story.
