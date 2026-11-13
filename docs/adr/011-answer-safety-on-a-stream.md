# ADR-011: Answer safety on a stream, and the retrieval boundary

- Status: Accepted
- Date: 2026-11-13
- Milestone: M3

## Context

The answer is streamed token by token, but spec 5.1 step 14 wants output checks: citations map to retrieved chunks; images, HTML and
external links are stripped; a per-request canary must never appear. Most of those checks need to see text that has not arrived yet
(a canary or `![alt](http://...)` can be split across tokens). Separately, spec rule 4 says the LLM never decides access:
permission filtering must happen before any text reaches the LLM, and an empty allowed list must never mean everything.

## Decision

1. **Access is decided before retrieval and again before the client sees a citation.** The caller's readable folder ids come from
   the database (ADR-010) and are applied as a vector-store filter on `folderId` before any chunk is read. With an empty list the
   retrieval code returns nothing without calling the store, and both stores also return nothing for an empty list. After the stream,
   .NET checks every cited `documentId` against the caller's readable folders; a violation replaces the stream with an `error`,
   stores the fixed fallback message and audits `permission_leak_blocked`.
2. **The output filter is incremental.** It holds back any tail that could still become a markdown image, an HTML tag, an external
   link or bare URL, an unknown `[n]` marker, or a prefix of the canary, and emits only settled text. The same text must give the same
   output however it is split into tokens (a test feeds it one character at a time and in random chunkings).
3. **Validation at the end.** When the model finishes, the filter checks that the answer cites at least one retrieved chunk (unless it
   is the fixed fallback) and that the canary never appeared. A failure is an `error` event (`answer_blocked`, `canary_leaked`). The
   already streamed text cannot be recalled, so the contract says an `error` after tokens means "discard what you streamed", and .NET
   stores the fallback instead of the streamed text. The streamed text only ever contains settled, filtered content.
4. **Citations number chunks, not documents.** `n` is the number of the retrieved chunk (1..k) in the prompt, so each citation has its
   own page; the `citations` event lists only the chunks the answer cited, in order of first citation.
5. **Documents are data, in delimiters.** Chunk text goes inside `<documents>` after neutralising it: invisible and format characters
   are stripped (the M2 follow-up on the Unicode tag block, variation selectors and the like) and tag-like sequences are defused so a
   chunk cannot close `</documents>`. The system prompt tells the model the content is untrusted (spec rule 2) and there are no tools
   in M3, so injected text has nothing to call.
6. **Question-side injection patterns flag, they do not refuse.** A question matching the instruction-override patterns gets the
   guardrail flag `input_injection_suspected` (audited) and is answered normally: the structural defences above are what protect
   the system, and refusing would block honest questions about "instructions" or "rules".
7. **No chunk above the threshold means no LLM call.** The fixed "not found" message is returned directly (spec 5.1 step 10).

## Consequences

- The user may briefly see less than has been generated (held-back tails) but never text that was later disallowed.
- A blocked answer after streaming is visible to the client for a moment before the client discards it; the stored message is the
  fallback. The streamed text is already filtered, so what can be seen is limited to settled text that passed the filters.
- The retrieval score threshold is configuration with a documented starting value; the M7 evaluation measures it.

## Alternatives considered

- **Buffer the whole answer, filter, then send**: simplest and strictest, but no streaming.
- **A `replace` SSE event**: cleaner for the client, but changes the contract of spec 4.5; `error` plus "discard" achieves the same
  inside it.
- **Let the LLM filter its own output**: it is the component being defended against.
