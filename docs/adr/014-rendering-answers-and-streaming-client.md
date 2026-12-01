# ADR-014: Rendering answers safely, and the streaming client

- Status: Accepted
- Date: 2026-11-17
- Milestone: M4

## Context

ADR-011 ends with a hand-off: the backend filter removes images, HTML, links with a scheme and `//host` targets, but says plainly that
**e-mail autolinks, `mailto:` text and bare domains can still pass**, and that the Angular renderer must sanitise with DOMPurify, allow only
links that start with `https://` or `http://` after trimming, open them with `rel="noopener noreferrer"`, and never rewrite `[n]` markers by string
replacement. Spec 4.4 says streaming uses `fetch()` with a `ReadableStream` wrapped in an Observable, with an `AbortController` for Stop.
Whatever the model (or a hostile document) makes it write is untrusted input to the user's browser.

## Decision

### Rendering (`shared/markdown`)

1. **Pipeline:** markdown, then HTML (ngx-markdown's `MarkdownService`, with Angular's own sanitiser as a first pass), then **DOMPurify with a
   short allow-list**, then a pass of our own over the links, then the `[n]` citation markers taken out of the shown text, on the DOM (they were buttons until [ADR-023](023-answer-display-earlier-rewrite-and-dropdowns.md); the sources are listed under the answer). The result is a `DocumentFragment` that is
   appended as it is. Nothing assigns `innerHTML`, and the HTML is never serialised and parsed again (that is how mutation XSS gets in).
2. **Allow-list:** paragraphs, line breaks, rules, emphasis, `code`/`pre`, quotes, lists, headings 1 to 6, tables, links. **No** `img`, `svg`, `math`,
   `script`, `style`, `iframe`, `object`, `form`, `input`, `button`, `base`, `meta`, `link` from the model; the only attribute is `href` (no `title`:
   a tooltip naming another host would spoof the destination label below; no `class`, `id`, `style`, `on*`, `data-*`, `aria-*`).
3. **Links:** after trimming, the value must **start with `http://` or `https://`** (not a `new URL(...)` scheme check, which lets `//host` and
   `\host` through). Anything else (`javascript:`, `data:`, `mailto:`, `//host`, `\host`, relative, empty, a control character first) loses the
   link and **keeps its text**. A link that stays gets `target="_blank"` and `rel="noopener noreferrer"`, whatever the model asked for. The rule is
   checked twice: DOMPurify's `ALLOWED_URI_REGEXP`, then our own pass (which does not depend on how DOMPurify treats whitespace).
4. **Citations (`[n]`):** *superseded by [ADR-023](023-answer-display-earlier-rewrite-and-dropdowns.md).* After sanitising, a walk over the **text nodes** (skipping those inside `a`, `code`, `pre`)
   **takes the `[n]` markers out of the shown text**, only for a source the server sent in the `citations` event (every well-formed marker while the answer
   still streams or after Stop). Nothing the model wrote is added to the page, an unknown `[n]` stays plain text, and a `[n]` that only forms after an element
   was removed between its parts is not one. Where taking a marker out would join what it kept apart, a space is left (`ht[1]tp://x`), and a marker between
   two groups of digits stays visible (the rule is in ADR-023). The sources are listed once under the answer, numbered 1, 2, 3 in the order the text first uses them, one entry per file
   with its pages. Until ADR-023 each marker was a `<button class="cite">` and a click highlighted the source below the answer; both are gone.
5. **Everything else from the server is text:** file names, chat titles, user names, audit details are interpolated by Angular (escaped), never
   put through `innerHTML`. Source-scanning and component tests check this with a file called `<img src=x onerror=...>.pdf`.
6. **Painting:** re-rendering the whole answer on every token is quadratic, so painting is coalesced to one per animation frame, and a result that
   arrives after a newer one was requested is dropped. A repaint depends on the **values** of the text and of the citation numbers, not on the array that
   holds them (the parent builds a new array on every change-detection pass, which first repainted every finished answer on every token; found in
   review and covered by two tests).
7. **It never fails and never hands back something huge.** An answer longer than 8,000 characters, a run of 24 quote markers, a tree deeper than 32
   levels, or input that makes the parser throw (marked overflows its stack on a few thousand `*` or `>`) is shown as **plain text**, which is inert. A
   blank bubble would look like a finished answer. (In Playwright's default headless shell about 170 nested quotes crashed the renderer.)
8. **Links show where they go.** A link survives only as `http(s)://` with `noopener noreferrer`, and is followed by its host in text the model cannot
   style (isolated from right-to-left text around it): `link text (host)`. An address a browser cannot use (`http://[123]/`) is not a link at all:
   it becomes its text. The system prompt forbids external links and the backend filter strips most, so any link in an answer is an anomaly; but
   ADR-011 says bare domains and `www.` text can pass the filter, marked's GFM autolinker turns them into links, and a click would send whatever the model
   put in the URL (for example the user's question, if a hostile document asked for it). Showing the host does not stop a click; it lets the reader see
   it. **Residual risk, for the M7 threat model and the owner:** answers may contain clickable external links. Removing them entirely (render every link
   as text) is a one-line change in `restrictLinks` if that is preferred.

### Streaming (`features/chat/data-access`)

9. `fetch` is called **only** in `ChatStream` (a test fails if it appears anywhere else), with the Authorization header, `cache: 'no-store'`, a
   correlation id, and the chat id validated as a GUID first (it comes from the address bar). Unsubscribing aborts the request: that is **Stop**.
10. **SSE parsing** is a pure class: `\n`, `\r\n` and `\r` line endings (also split between chunks), comments, `event:` and multi-line `data:`, a byte
   order mark, a frame that never ends is never delivered, and a frame (or a line that never ends) over 1 MB is refused. Bytes are decoded with one
   `TextDecoder` (`stream: true`), so a character split between two chunks arrives whole. Tests give the **same events however the stream is cut**:
   at every position, one byte at a time, 300 random cuttings, including inside a 4-byte emoji.
11. **A stream that ends with neither `done` nor `error`** becomes an `error` event (`interrupted`), so the screen never waits for an answer that has
   silently died. So do a 200 that is not an event stream (a proxy's error page), invalid JSON, or an event that does not match the contract
   (`protocol_error`); an unknown event name is skipped so the server can add events later (`tool`, M6, is known and ignored by the screen).
12. **An `error` after tokens means "discard what was streamed"** (ADR-011): the partial text is removed, an error note says why in words (the relay
    sends fixed text per code, ADR-011 point 10), and the stored conversation is **read again**, so the screen shows exactly what the server saved (the
    fixed fallback), not what happened to stream.
13. **Stop** keeps what has arrived and marks it "Stopped. This partial answer was not saved." (the server stores no assistant message for an
    aborted turn, ADR-010). A question the server refused before answering (429, 502, no network, an over-long question) is put back in the box.
14. Before the first byte only, a 401 refreshes and retries once (ADR-013). The store lives in the chat **shell component** (the parent of
    `/chat` and `/chat/:id`), not in the page and **not in a route provider**: re-creating the page when a new chat gets its address must not cut the
    stream, but leaving the chat area, or the session ending, must destroy the store (a route-level provider is kept for the life of the app: see
    ADR-013, "Found in review"). The shell also provides the markdown parser, so ngx-markdown, marked and DOMPurify (about 120 kB) are downloaded with
    the chat and not by every visitor (the initial bundle is 320 kB; a build test checks this).

## Verified how

- Unit tests: an attack corpus of 100+ shapes (every ADR-011 bypass, mutation-XSS shapes, entity and whitespace tricks in schemes), an invariant check
  on every result (only allowed tags and attributes, every link http(s) with `rel`/`target`, and the result **survives a serialise-and-parse round trip
  unchanged**), and 400 random markdown-ish strings. Three deliberate weakenings (any href accepted, `img` allowed, citations inside links) each made
  tests fail, 57, 14 and 1.
- Playwright, in real Chromium: a scripted answer containing `<img onerror>`, `![x](https://evil/p.png)`, `<script>`, `javascript:` and `//host` links
  renders as text and a table, with no image, script or handler, and exactly one link (`https`, `noopener noreferrer`, `_blank`).
- Real run against `ng serve` found a defect no other test could: **the Vite dev server could not pre-bundle `ngx-markdown`** because it imports the
  optional `marked-katex-extension` dynamically, and the whole app showed an error overlay. The production build and the unit tests were fine.
  `angular.json` now lists it in `externalDependencies`.

## Consequences and limits

- **Deviation noted:** spec 3 names ngx-markdown + DOMPurify. Both are used, but ngx-markdown only turns markdown into HTML (its `parse` is
  asynchronous, which is why painting guards against stale results); the component, the DOM post-processing and the sanitiser configuration are
  ours, because that is the part that must be exact and testable. Angular's sanitiser logs a console warning for each URL it strips (dev mode).
- The streamed text is only as safe as the server's filter plus this renderer; ADR-011 records that the primary access control is the folder filter
  before retrieval, and that a citation check after the fact can only be detective for text already on screen.
- A very long answer is re-parsed in full on each frame; with the 1,000-token answer budget this is cheap. If answers grow, parse incrementally.
- Table cells and code blocks scroll horizontally instead of wrapping; there is no syntax highlighting, maths or diagrams (the optional
  ngx-markdown plugins are not installed).

## Alternatives considered

- **`innerHTML` with Angular's sanitiser only:** it strips scripts but keeps `class`, `style` and more than a chat answer needs, and gives no hook
  for the link rule or citations.
- **EventSource:** cannot send the Authorization header.
- **Rewriting `[n]` in the markdown before parsing:** the exact thing ADR-011 forbids (a marker next to `](` can change what the parser sees).
