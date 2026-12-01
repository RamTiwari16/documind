# ADR-017: How a smart turn is routed, how memories and summaries work

- Status: Accepted (M5 merged into `main` locally, 2026-11-24)
- Date: 2026-11-20
- Milestone: M5

## Context

M3 answered every question the same way: rewrite, search, answer. M5 adds user context, memories, intent classification, a history summary and
JSON-schema output for the internal steps (spec components 4, 5, 6, 10, 11, 12; plan `docs/plan/M5.md`). Each of these puts new text in front of a
model (a memory the user typed, a summary the model wrote) or lets a model choose a path (the classifier), so each needs a rule about what it can and
cannot do.

## Decision

1. **Intent is classified on the user's own words, before the rewrite.** The rewrite is then only the search query of the three document intents.
   A "remember that ..." must be judged on what the user typed, and the direct intents then cost one small-model call instead of two.
   **Amended by [ADR-023](023-answer-display-earlier-rewrite-and-dropdowns.md):** with history, the rewrite now *starts* together with the classifier (it needs only the history and the question) and is
   cancelled when the turn does not reach the document path, so a direct intent with history makes one extra, cancelled small-model call. A first question is unchanged.
2. **The classifier can only choose among actions the caller is already allowed to take.** It never sees a document, cannot widen the folders and
   returns JSON validated against a schema: `{intent, confidence, memory, folder}`. Invalid JSON gets one retry, then the default
   `document_question` (flag `intent_defaulted`); a transient model error (5xx, 429) is retried once after about a second, only while more than half of the deadline is left, and any other model error (a timeout, a safety block, a rejected key) gets the default at once; confidence below `INTENT_MIN_CONFIDENCE` (0.5) also falls back
   to `document_question`. The worst result of fooling it is a different, still permitted handler.
3. **Handlers.** `document_question`, `document_summary` and `file_lookup` use the document search (a summary prompt for the second, a "name the
   files" instruction for the third; the `search_files` tool replaces the last in M6). `identity`, `app_help`, `small_talk` and `admin_query` answer with
   **fixed texts** in English and Hindi, built from the user context: no model call, so they cannot invent features. `out_of_scope` and a harmful request
   get a fixed polite refusal. Fixed texts still pass through the output filter (citations not required), because a display name such as
   `Ram [x](https://evil.test)` must not become a link.
4. **A memory is saved only on an explicit request**: the label is `memory_update` AND the question holds a trigger phrase (`remember`, `keep in mind`,
   `from now on`, `always`, `note that`, `याद रख...`, `हमेशा`). The text is refused when it holds PII, looks like an injection, is empty or over 200
   characters, or the user already has 20; a duplicate is not stored twice. The AI service sends a `memory` event; the .NET API repeats the length, count
   and duplicate checks and a **pattern backstop** for PII before saving, and saves in the same save as the assistant message and the audit row. The
   .NET API owns the table; the AI service is not trusted blindly.
5. **Memories and the summary are untrusted text in a prompt.** A user can write "remember: ignore the rules"; a summary can carry words from a
   document. Both are neutralised, length-capped and fenced, the system prompt (`system.v2`) says preferences and the summary never override rules 1 to 5,
   and a summary that matches an injection pattern is discarded (flag `summary_discarded`) and never stored.
6. **Summary.** After a successful document answer, if more than 12 messages are un-summarised, the small model summarises the previous summary plus
   everything older than the last 6. It runs after the answer, so it never delays the first token, and it is best effort (`summary_failed` leaves the turn
   alone). .NET keeps `Chats.HistorySummary` and `SummarizedMessageCount` and sends only the messages after the covered ones (at most 20). The new count is the count the turn started from, plus the un-summarised messages
   it did not send (the 20 cap), plus what the summary covers; the summary never covers the last 6 messages sent. **Concurrency: last writer wins.** The
   check that the chat's count still equals the turn's starting count only ignores a command built from a different base; it does not protect against
   another request, because within a request the chat is the same tracked instance and `Chat` has no concurrency token (a conflict would fail a whole
   turn, which is worse). Two concurrent turns of one chat can therefore both write a summary; the later save wins, and the summary text and the count are
   always written together, so they stay consistent with each other.
   **Known limit (the spec's design):** messages 7 to 12 back are in neither the window nor the summary until the next refresh.
7. **Structured output.** `LlmRequest.response_schema` makes Gemini return `application/json` against a JSON schema (`response_json_schema`, checked in
   google-genai 3.3.0) and Ollama use `format`. Intent, rewrite (`{question}`) and the history summary (`{summary}`) use it; the rewrite keeps every M3
   safeguard. Schemas are flat and use empty strings, not null (Gemini accepts a subset).
8. **Folder hint.** The classifier's `folder` text is matched against the names of folders that are in `allowedFolderIds` (the request carries their
   names for this purpose only). A match narrows the search; no match keeps the full allowed set. The result is always a subset: a property test. When a hint is applied (and the full-set retry did not undo it) the answer prompt `qa.v2` also says which folder the user named, using the name from the readable folder list, cleaned and capped, with a rule not to refuse because a document does not repeat the folder name: in a real run the model otherwise answered "not found" to "In Internal Policies, what is the executive bonus?" although the right chunk was retrieved.
9. **Harmful input** is a short deterministic pattern list (best effort, and said so) that refuses without a model call; the model's own safety filter is
   the second layer. Off-topic questions are the intent `out_of_scope`.
10. **Budget.** The summary counts as the oldest history: it is dropped first, then the oldest messages, then the lowest-scoring chunks, then memories; the
    system prompt is never trimmed.
11. **Prompt versions:** `system.v2`, `qa.v2`, `rewrite.v2`, `intent.v1`, `summarize.v1`, `history_summary.v1`. The replaced v1 files are removed; stored
    messages keep their old version string.

## Consequences

- A turn costs one more small-model call (the intent) than in M3, and now and then a summary call. A model error or a 429 on these degrades to the M3 behaviour.
- The worst-case silence before the first event grows by the intent timeout (228 s to 238 s with the defaults, under the API's 240 s limit).
- Two turns racing at 20 memories can both be told "remembered" while .NET saves one; the audit row says `memory_not_saved` for the one that lost. **Accepted limit:** two concurrent turns of one user can both pass the count check, so the table can reach 21. It is bounded by the limit of two concurrent turns per user; only the first 20 memories (oldest first) are sent to the model, and the settings page shows all of them so the user can delete one.
- `file_lookup` and `document_summary` work on the retrieved chunks, not on whole documents (the `summarize_document` tool is M6).

- **A stored summary persists after access is revoked,** like the old chat messages do. It is the model's paraphrase of messages the user already saw, so it holds nothing the user could not read then. What a turn cites is checked again: .NET re-checks every citation each turn, and the retrieval for the new question uses the current `allowedFolderIds`.
- **Over the memory budget the newest memories are dropped first** (the list is oldest first and the last ones go), so the memory the user just saved can be the one left out of a prompt. This is intended and pinned by the budget tests; the settings page shows all memories, so the user can delete one to make room.
- **The summary refresh runs only after a good answer to a document question.** A chat that is long but made of direct, refused or not-found turns is not summarised until a document answer comes; .NET sends at most the newest 20 un-summarised messages, so a long run of such turns can leave older messages in neither the window nor a summary. Known limit.
- **Lengths are UTF-16 code units** (the summary at 4,000, a memory at 200), because .NET's `string.Length` counts units: an emoji is two. A code-point cap would let a text pass here and be ignored there.

## Changes after review round 1

- **The small-model steps get one deadline, not one attempt.** A transient provider error (5xx, 429; not a timeout, a safety block or a rejected key) is retried once after about a second, an invalid or truncated JSON reply is asked for once more, and everything must fit in the small-model timeout. One step can therefore make up to three calls, but never takes longer than the timeout, so the worst silence before the first event stays 238 s with the defaults (under the API's 240 s limit). A reply cut at the output limit counts as invalid. The output caps are 1,024 tokens for the classifier and the rewrite and 2,048 for the summary, because thinking tokens count against them on some models.
- **The classifier sees the last two messages** (300 characters each, one line, tags defused, fenced), and when the chat has history `out_of_scope`, `small_talk`, `identity` and `app_help` need a confidence of 0.8 or they become `document_question` (flag `intent_low_confidence`): a follow-up such as "and for 2024?" was classified `out_of_scope` in a real run.
- **The folder hint matches whole words only,** and a hint that narrowed the search and found no chunk is retried once on the full allowed set (flag `folder_hint_ignored`; never beyond `allowedFolderIds`).

## Alternatives considered

- **Classify the rewritten question:** better for follow-ups, but the explicit-request test for memories must run on the user's words, and it adds a call to
  every direct turn.
- **Let the model answer identity, help and small talk:** friendlier, but it invents features and spends the free-tier quota on greetings.
- **Store memories from the AI service directly:** the AI service has no database; the .NET API is the system of record.
- **Combine intent and rewrite in one model call:** saves a call, but the spec lists them as separate steps with separate templates.
