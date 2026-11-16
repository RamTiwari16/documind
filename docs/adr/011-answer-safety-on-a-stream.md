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
   retrieval code returns nothing without calling the store, and both stores also return nothing for an empty list; a store hit
   outside the allowed folders is dropped and flagged. When the `citations` event arrives, .NET checks every cited `documentId`
   against the caller's readable folders in SQL; a violation replaces the stream with an `error`, stores the fixed fallback message
   and audits it with the offending document ids: `permission_leak_blocked` for a document in a folder the caller cannot read,
   `citation_document_missing` for one that no longer exists (for example orphan chunks after a delete), both failing closed.
   **What this gate is, precisely:** the primary control is the folder filter before retrieval. The .NET check compares SQL's folder
   of the cited document with the caller's list, so it can only fire when the vector-store payload and SQL disagree (an ingestion
   bug, or a compromised worker writing a chunk with a foreign `folderId`). It is *preventive* for the citation metadata, the stored
   message and the history that is replayed into later prompts, and only *detective* for the streamed text: by then the model has
   seen the chunk and the tokens are on the screen. Closing that last gap needs a pre-token `sources` event listing the document ids
   of every chunk in the prompt, checked before the first token is forwarded; that adds a field to the spec 4.5 contract, so it is
   recorded as a follow-up (PROGRESS.md) and not done in M3. The exposure needs a worker that is already compromised, which can in
   any case plant arbitrary text in the folder's own chunks.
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
   are stripped (the M2 follow-up on the Unicode tag block, variation selectors and the like; ZWJ and ZWNJ are kept only between two
   Devanagari characters, where Hindi conjuncts need them) and tag-like sequences are defused so a chunk cannot close `</documents>`
   (every `<` and `>` in chunk text becomes a guillemet, so "x < 5" reads slightly differently: a known cosmetic limit). The system prompt tells the model the content is untrusted (spec rule 2) and there are no tools
   in M3, so injected text has nothing to call.
6. **Question-side injection patterns flag, they do not refuse.** A question matching the instruction-override patterns gets the
   guardrail flag `input_injection_suspected` (audited) and is answered normally: the structural defences above are what protect
   the system, and refusing would block honest questions about "instructions" or "rules".
7. **No chunk above the threshold means no LLM call.** The fixed "not found" message is returned directly (spec 5.1 step 10).
8. **The rewritten question is untrusted too.** The follow-up rewrite sees stored assistant answers, so a chunk could make the model
   quote an instruction that a later rewrite then carries into the prompt's `Question:` line, outside `<documents>`. The rewrite is
   scanned with the same injection patterns; a suspicious or implausibly long rewrite (more than 2x the original plus 100 characters)
   is discarded in favour of the original question and flagged `rewrite_injection_suspected`. The rewrite runs for every question
   that has history (no "needs rewrite?" heuristic: pronoun lists per language cost more bugs than the one small-model call), fails
   fast (one attempt, short timeout, no Ollama) and falls back to the original question on any failure.
9. **Markdown reference definitions.** CommonMark lets a `[label]: //host/path` definition appear after a blockquote or list marker,
   and a later `![label]` or `[label]` then becomes an image or link to it. The filter therefore treats a citation label followed by
   `:` as a definition wherever it appears and writes `[1] :` instead.

## Consequences

- The user may briefly see less than has been generated (held-back tails) but never text that was later disallowed.
- A blocked answer after streaming is visible to the client for a moment before the client discards it; the stored message is the
  fallback. The streamed text is already filtered, so what can be seen is limited to settled text that passed the filters.
- The retrieval score threshold is configuration with a documented starting value; the M7 evaluation measures it.
- The canary catches a plain, case-folded copy while streaming and a spaced or punctuated copy at the end; base64, reversed and
  homoglyph forms are not caught. It is a leak alarm for a prompt that holds nothing secret (rules plus the user's own name, role
  and department), not a secret store.
- The filter removes images, HTML, links with a scheme and `//host` targets; **e-mail autolinks, `mailto:` text and bare domains such
  as `evil.com/x` can still pass.** The Angular renderer (M4) must therefore sanitise with DOMPurify, allow only links whose href, once trimmed, starts with `https://` or `http://`
  (a check through `new URL(href, base).protocol` lets protocol-relative `//host` and `\host` through), open links with `rel="noopener noreferrer"`, and never rewrite `[n]` markers by string replacement.
- Stored assistant messages and their citations stay readable by the chat's owner after a folder grant is revoked: the permission
  model covers retrieval, not history. Recorded for the M7 threat model.

## Alternatives considered

- **Buffer the whole answer, filter, then send**: simplest and strictest, but no streaming.
- **A `replace` SSE event**: cleaner for the client, but changes the contract of spec 4.5; `error` plus "discard" achieves the same
  inside it.
- **Let the LLM filter its own output**: it is the component being defended against.

## Added after review round 1

10. **Relayed text is fixed, not copied.** The relay sends its own text for every error code, and model, intent and template names reach the
    client and the database only if they are plain labels (otherwise `unknown`). Whatever the AI service writes in an `error` message is
    dropped: the code says what kind of failure it was, which is all the client needs.
11. **The rewrite call is cheap on purpose.** One attempt on the primary model with a 10 s timeout, no retries, no Ollama. The rewrite is an
    optimisation (a better search query); its failure costs nothing, so it must not be allowed to eat the 4 minutes the answer may need.
    `Settings.worst_case_first_token_seconds` adds the whole chain up and a test keeps it below the .NET idle limit.
12. **A rewrite is untrusted too.** Its text is scanned like a question: an injection pattern the question did not have, or a runaway
    length, makes the turn use the user's own words and sets `rewrite_injection_suspected`.
13. **Missing, not ready and hidden are three different things.** A cited document in a folder the caller cannot read is a permission
    violation whatever its status (denied, audited as such, wins). One that does not exist (`citation_document_missing`) or exists but is
    pending, processing or failed (`citation_document_not_ready`: a reprocess leaves the old chunks searchable) is a broken answer (failure).
    All block the answer and every id goes to the audit row. While a document is being reprocessed, a question whose best chunks come from
    it is blocked rather than answered from the others: fail closed. The better fix is for the AI service to skip documents that are not
    ready (a status in the Qdrant payload); recorded as a follow-up.
14. **A citation that loses its target is followed by a space** (found in review round 2). `[1](a)(//host/x)` became `[1](//host/x)`: the
    filter removed `(a)`, wrote `[1]`, and the next parenthesis joined it into a working link. Every removal that leaves a `]` or a
    `[n]` behind now separates it from what follows, and a dense bracket-and-parenthesis fuzz plus the CommonMark oracle check it.
15. **Lengths.** The question limit counts UTF-16 units on the .NET side and code points in the AI service, so a question of 1,001 to
    2,000 emoji can be refused by .NET first: the safe direction. A bare address is read up to 2,048 characters; the rest stays text.
