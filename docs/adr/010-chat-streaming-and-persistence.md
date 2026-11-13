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
   502 (`Chat.AiUnavailable`) and no SSE byte has been written; after that a failure is an `error` event.
4. **Events.** The contract is the one in `docs/plan/M3.md`. .NET forwards `meta`, `token`, `citations`, `error` and adds `messageId`
   to `done`. After streamed tokens, an `error` means the client must discard them: .NET stores the fixed fallback message instead.
5. **Abort and failure.** A client that disconnects cancels the upstream call; the turn is audited `chat.message_aborted` and no
   assistant message is stored (the user message stays). A stream that ends with neither `done` nor `error` is an upstream failure.
   Cancellation is not logged as an error (ADR-006).
6. **Chats are private.** A chat is visible to its owner only; another user's chat id, an Admin's included, is a 404 identical to an
   unknown id. The audit log is the Admin's oversight tool, not the chat content.
7. **Limits.** Messages per user per minute (`RateLimiting:ChatPerMinute`) and concurrent streams per user
   (`RateLimiting:ChatConcurrentPerUser`) are resource filters keyed on the token's `sub`, sharing code with the upload limits.
   Question length is validated (max 2,000 characters, 400 `Validation.Failed`) before any upstream call.
8. **Context for Python** is built only from server-side facts: the caller's readable folder ids (new contract `IReadableFolders`;
   none means an empty list, which Python treats as "nothing", never "everything"), the user's name, role, department and language,
   and the last 6 messages of this chat. No token, key or password is ever in it.

## Consequences

- The controller for the turn is small, and the whole turn is testable without HTTP by faking `IAiChatClient`.
- A turn that is cut half way costs the user a re-ask; the message is not resumed.
- An upstream that never sends `done` is detected only when its connection closes; the per-request timeouts live in the HTTP client
  (header timeout) and in the AI service (first-token timeout).

## Alternatives considered

- **One handler that returns `IAsyncEnumerable` and does everything**: simpler, but it would bypass the guard decorator and mix the
  persistence rules into the stream.
- **Buffer the whole answer in .NET and send it at the end**: easy to validate, but it removes streaming, the point of the feature.
- **Save the assistant message as the tokens arrive**: gives a resumable stream, but half-written rows, extra writes per token and
  a harder audit story.
