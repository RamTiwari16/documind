# ADR-023: Hidden citation markers, an earlier follow-up rewrite, and one dropdown design

Status: accepted (2026-12-01, on the owner's request after the first Docker run). Amends [ADR-014](014-rendering-answers-and-streaming-client.md) (the rendering pipeline's last step) and [ADR-017](017-smart-turn-routing-memory-and-summary.md) (the order of the first two model calls).

## Context

The first run of the whole stack under Docker (2026-12-01) showed three things the owner did not want:

1. **Citation numbers in the text.** An answer read "…reasons [5]. …notice [5]. …[3]", with a list under it that began at 5, then 3. The numbers are the position of each chunk in the context the model was given, so they are not 1, 2, 3, and the reader has no use for them.
2. **Slow answers** (26.7 s for one question that worked, a timeout and a cancelled request for the one before it). From the AI service's log, the successful turn spent 1.3 s on the intent step, 4.8 s on the follow-up rewrite, 0.03 s searching, and 19 s waiting for the answer model's first word.
3. **Dropdowns:** in the Night palette, the names in the audit page's *Person* list were dark text on a near-black list (unreadable); the native lists were square and used the browser's own blue highlight; the Material lists had no edge; and the closed *Role* field cut its sentence off (`Viewer (reads documents, asks qu…`).

## Decision

### 1. The markers are hidden; the sources are listed once, numbered 1, 2, 3 (display only)

* The server is unchanged: the model still writes `[n]`, the output filter still checks every marker against the chunks that were retrieved, the message is stored with its markers, and the `citations` event still lists `{n, documentId, fileName, page}` (ADR-011, A10).
* The browser takes the markers out of the **shown** text (`hideCitationMarkers` in `shared/markdown/answer-html.ts`), on the DOM, text node by text node, as before. Nothing the model wrote is added to the page. A marker inside a link, inline code or a code block is left alone.
  * A **finished** answer: only the markers whose number the server sent are hidden. A `[7]` that was not sent stays visible, as before.
  * An answer that is **still arriving or was stopped** has no list yet, so every well-formed marker is hidden, and so is the start of one (`[`, `[1`) at the very end of the text. Otherwise `[5]` would show for the whole answer and vanish at the end.
  * Spaces before a removed marker go with it, and runs such as `[3][5]` or `[3], [5]` are removed as one (no `,.` left behind).
* The list under the answer (`features/chat/ui/sources.ts`) is ordered by where the answer first uses each source, numbered 1, 2, 3 by the screen, and joins the pages of one file: `HR Policy Manual.pdf, pages 78, 82`. Sources the text never mentions come last. It reads only the server's own list, so it cannot show a source the server did not send.
* **Removed:** the `[n]` button that highlighted its source (there is no marker to press).
* **What this costs:** the reader can no longer see which sentence a source supports, only which sources the answer used. The owner chose that. The stored message still has the markers.

### 2. The follow-up rewrite starts with the intent classifier

The rewrite needs only the chat history and the question, not the intent label. With history, `ChatOrchestrator` now starts it at the same moment as the classifier and the document path uses its result, so a follow-up question waits for the longer of the two small-model calls, not for both. **That saves the duration of the shorter one**: 1.3 s in the logged turn (intent 1.3 s, rewrite 4.8 s), so about a second or two, not more. It does not touch the 19 s the answer model took, which is the bulk of the wait.

* A turn that does not reach the document path (a fixed reply, a refusal, a memory, a tool turn that does not fall back) **cancels** the pending rewrite; a client that leaves does the same; its tokens are never counted (`done.tokensIn/Out` is unchanged for those turns).
* **What this costs:** one extra small-model call for a turn **with history** that turns out not to be a document question (small talk, identity, out of scope, memory, a completed tool turn). A first question makes no rewrite call at all, as before. Against the free tier's per-minute quota that is a real but small cost.
* Nothing about access changes: the folders searched still come only from the caller's `allowedFolderIds`; a rewrite can only change the search words (ADR-017).

**Measured, and deliberately not built.** The first idea was a setting for the model's thinking level. The documentation says `gemini-3.1-flash-lite` already runs at the lowest level (`minimal`), and a probe with an answer-sized prompt did not support the idea. Three calls each, real model, 2026-12-01:

| Call | First word, median (lowest, highest) | Failures |
|---|---|---|
| answer, no thinking config | 29.5 s (1.1, 57.9) | 1 server error in 3 |
| answer, `minimal` | 1.1 s (1.1, 1.2) | 0 |
| answer, `low` | 1.4 s (1.3, 2.9) | 0 |
| intent-sized, no thinking config | 0.9 s (0.7, 1.0) | 0 |
| intent-sized, `minimal` | 7.8 s (0.6, 20.6) | 0 |

The same request took from 0.6 s to 58 s, and a no-config call (documented as the same level as `minimal`) was both the fastest and the slowest. That is Google's free tier varying from call to call, not a setting; three calls are too few to tune anything, so no thinking setting was added. **Not done, and an owner decision:** a shorter *first-token* deadline with a retry would cut those spikes (a stalled call would be abandoned after, say, 10 s instead of 30 s), but it would also turn a slow call that would have worked into a failure, spend more of the quota, and count towards the circuit breaker (ADR-020). Hedged duplicate requests would double the quota use.

### 3. One dropdown design, correct in every palette

* **The Night bug:** Material colours the options of a native `<select>` inside a form field with `--mat-sys-neutral10` (near black) whatever the palette is. `--mat-form-field-select-option-text-color` and the disabled variant now follow the palette (`styles.scss`).
* **Native lists** (the pills in the tables, `.dm-select`, and the select in a Material field) use `appearance: base-select` where the browser has it (Chrome and Edge 135 and later; the check is `@supports`): a rounded, outlined list in the palette, the chosen row on the sunk colour with a check, the keyboard ring kept (inside the list). Other browsers keep their own list, and `option` still carries the palette's colours for them. One shared mixin (`dm-select-popup`, `styles/_console-pages.scss`).
* **Material panels** (a Material select, the account and theme menu) get an outline, a shadow and the same corner. The select panel's corner needs the class repeated because Material's own rule has the same weight and is added later.
* The closed *Role* field shows `Viewer`, not the sentence (`mat-select-trigger`); the sentence stays in the list.

## What was and was not verified

* **Verified:** the Python, Angular and architecture suites (see PROGRESS.md); five of the new tests fail when the rewrite is made sequential again (checked by putting the old order back); screenshots of the admin screens in the Sage and Night palettes, before and after, taken with Chromium 159 against the rebuilt stack.
* **Not verified:** Firefox and Safari (they keep their own lists, which this change only gives the palette's colours); the other two palettes (Paper, Lilac) were not photographed, but they use the same variables; the saving from the earlier rewrite is not benchmarked: it is about a second, and Gemini's own latency varies by tens of seconds from call to call.
