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
* The browser takes the markers out of the **shown** text (`hideCitationMarkers` in `shared/markdown/answer-html.ts`), on the DOM, text node by text node, as before. Nothing the model wrote is added to the page. A marker inside a link, inline code or a code block is left alone. The same pass runs on the plain-text fallback (an answer over 8,000 characters, a parser failure), so no `[5]` is left beside a list numbered 1, 2, 3.
  * A **finished** answer: only the markers whose number the server sent are hidden. A `[7]` that was not sent stays visible, as before.
  * An answer that is **still arriving or was stopped** has no list yet, so every well-formed marker is hidden, and so is the start of one (`[`, `[1`) at the very end of the text. Otherwise `[5]` would show for the whole answer and vanish at the end.
  * Spaces before a removed marker go with it, and runs such as `[3][5]` or `[3], [5]` are removed as one (no `,.` left behind).
  * **Removing a marker must not change what the words around it say** (found by the security review, twice). The server checks the text *with* its markers in it, and its output filter and PII masker read a marker as a separator (the masker blanks it), so `ht[1]tp://evil.test/c` passes them. Taking the marker out would show `http://evil.test/c`, and `2345 [1] 6789 [2] 0124` would show as an Aadhaar-shaped number the masker never matched. The first fix looked at one character on each side inside one text node and was **not enough** (round 2 of the review broke it with a no-break space, a line break, bold text around the marker, digits outside the first 65,536 code points, `user@example[1].com`, `98765[1]- 43210` and `3[1].5`). The rule now reads the **whole block** of the answer as one string, across inline elements, whatever markup surrounds the marker, and has two parts:
    * **Digits.** Take the nearest letter or digit on each side of the marker, stepping over what a number can be written with (the detector's own view, ADR-018: white space of any kind, invisible characters, dashes, `.`, brackets, `+`, `/`, and other markers) and reading characters as the detector folds them (NFKC, whole code points, so circled, full-width and "mathematical" digits count). If both are digits and at most six separator characters sit between them, the marker is **not hidden**: hiding it would show two groups the masker saw apart as one number.
    * **Words.** Where the marker sat between two words that would join, **one space is left in its place** (`ht tp://evil.test/c`, `user@example .com`). No space is left only when what follows is the end of a phrase: white space, the end of the block, or closing punctuation that is itself followed by one of those (`word [1].` becomes `word.`; `www[1].evil.test` does not become a host).
    * **This is a bounded heuristic, not a proof.** It cannot know every pattern the masker or a reader would read as one value. It errs toward showing a marker: a look around a marker that gives up (a hostile run of more than 256 characters of markers) leaves the marker visible, and a number followed by a marker and then a sentence that starts with a number (`... 2023 [1]. 2024 ...`) keeps the marker visible. The scan is linear and each look is bounded (the first version used patterns that took 130 to 220 ms on a long run of spaces; now about 5 ms).
* The list under the answer (`features/chat/ui/sources.ts`) is ordered by where the answer first uses each source, numbered 1, 2, 3 by the screen, and joins the pages of one file: `HR Policy Manual.pdf, pages 78, 82`. Sources the text never mentions come last. It reads only the server's own list, so it cannot show a source the server did not send.
* **Removed:** the `[n]` button that highlighted its source (there is no marker to press).
* **What this costs:** the reader can no longer see which sentence a source supports, only which sources the answer used. The owner chose that. The stored message still has the markers. A `[n]` that stays visible (inside code or link text, one the server did not send, or between digits) keeps the model's own number, which is **not** a list number; and while an answer streams, or after Stop, every marker is hidden and there is no list yet (threat model OH-4).

### 2. The follow-up rewrite starts with the intent classifier

The rewrite needs only the chat history and the question, not the intent label. With history, `ChatOrchestrator` now starts it at the same moment as the classifier and the document path uses its result, so a follow-up question waits for the longer of the two small-model calls, not for both. **That saves the duration of the shorter one**: 1.3 s in the logged turn (intent 1.3 s, rewrite 4.8 s), so about a second or two, not more. It does not touch the 19 s the answer model took, which is the bulk of the wait.

* A turn that does not reach the document path (a fixed reply, a refusal, a memory, a tool turn that does not fall back) **cancels** the pending rewrite **at the moment the route is known** (not when the turn ends: a tool turn can take longer than the rewrite); a client that leaves does the same. A rewrite still running is cancelled and **not counted**; one that had already finished **is counted** in `done.tokensIn/Out` (the call was made). An unexpected failure of an unused rewrite is logged by type only.
* **The circuit breaker's single trial (found by both reviews).** After a cooldown the breaker lets one call through. The classifier takes it, so the rewrite that started beside it is refused at once (`LlmCircuitOpenError`, no call made). The turn now asks for the rewrite **once more** after the classifier has finished, when the breaker is closed again; if it is still open the second try is refused at once too, with no call and no wait. Any other failure is not retried (that would double a real outage's wait). Without this the first follow-up after an outage was searched with the user's literal words.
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

The answer-sized request took from 1.1 s to 57.9 s (and one call failed with a server error); the same prompt with `minimal` took 1.1 s each time, and the small-model request with `minimal` ranged from 0.6 s to 20.6 s. A no-config call (documented as the same level as `minimal`) was both the fastest and the slowest of the answer-sized group. Where a row had one failed call, its median is the mean of the two values left. That is Google's free tier varying from call to call, not a setting; three calls are too few to tune anything, so no thinking setting was added. **Not done, and an owner decision:** a shorter *first-token* deadline with a retry would cut those spikes (a stalled call would be abandoned after, say, 10 s instead of 30 s), but it would also turn a slow call that would have worked into a failure, spend more of the quota, and count towards the circuit breaker (ADR-020). Hedged duplicate requests would double the quota use.

### 3. One dropdown design, correct in every palette

* **The Night bug:** Material colours the options of a native `<select>` inside a form field with `--mat-sys-neutral10` (near black) whatever the palette is. `--mat-form-field-select-option-text-color` and the disabled variant now follow the palette (`styles.scss`).
* **Native lists** (the pills in the tables, `.dm-select`, and the select in a Material field) use `appearance: base-select` where the browser has it (Chrome and Edge 135 and later; the check is `@supports`): a rounded, outlined list in the palette, the chosen row on the sunk colour with a check, the keyboard ring kept (inside the list). Other browsers keep their own list, and `option` still carries the palette's colours for them. One shared mixin (`dm-select-popup`, `styles/_console-pages.scss`).
* **Material panels** (a Material select, the account and theme menu) get an outline, a shadow and the same corner. The select panel's corner needs the class repeated because Material's own rule has the same weight and is added later.
* The closed *Role* field shows `Viewer`, not the sentence (`mat-select-trigger`); the sentence stays in the list.

## What was and was not verified

* **Verified:** the Python, Angular and architecture suites (numbers in PROGRESS.md); each rewrite behaviour has a test that fails when that behaviour is put back to the old form (no early start, no breaker retry, no early discard, no counting of a finished rewrite: checked one by one); screenshots of the admin screens in the Sage and Night palettes, before and after, taken with Chromium 159 against the rebuilt stack.
* **Not verified:** the two citation tests in `e2e/happy-path.spec.ts` (rewritten, not run); Firefox and Safari (they keep their own lists, which this change only gives the palette's colours); the other two palettes (Paper, Lilac) were not photographed, but they use the same variables; the saving from the earlier rewrite is not benchmarked: it is about a second, and Gemini's own latency varies by tens of seconds from call to call.
