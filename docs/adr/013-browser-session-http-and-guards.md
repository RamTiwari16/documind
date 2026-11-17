# ADR-013: The browser's session, the HTTP pipeline and the guards

- Status: Accepted
- Date: 2026-11-17
- Milestone: M4

## Context

ADR-002 fixed the server side of sign-in: a 15-minute access token the Angular app keeps in memory, a 7-day refresh token in an
HttpOnly + Secure + SameSite=Strict cookie that is **rotated on every use**, reuse of an old one revoking the whole family, and a
consequence for the client: "refresh through a single flight and retry once on 409". Spec 14 adds that guards and `has-role` are for
usability only. This ADR records how the Angular app honours both.

## Decision

1. **The access token lives only in memory** (`TokenStore`, a signal). Never `localStorage`, `sessionStorage`, IndexedDB, a cookie or a URL.
   A reload loses it on purpose: `provideAppInitializer` calls `POST /api/auth/refresh` once before the first navigation, so the guards see
   the truth. A 401 there means "signed out", not an error. A source-scanning test (`tools/security-rules.test.js`) fails if any production file
   mentions those storages, and an e2e test checks the browser after sign-in (the token is in none of them; the refresh cookie is HttpOnly and
   SameSite=Strict).
2. **One refresh at a time.** `AuthSession.refresh()` shares one in-flight request between every caller (`shareReplay`), because a second
   parallel refresh would present the already-replaced token and look like theft. A 409 (the rotation lost a race with another tab, whose cookie is
   already in the shared jar) is retried **once** after a short delay; a second 409 ends the session. A refresh answered 400, 401 or 403 ends the
   session; a network failure, 429 or 5xx does **not** (it may pass, and the user may still hold a valid token).
   **Across tabs** a refresh takes a Web Lock (`navigator.locks`, name `documind-refresh`): the second tab waits until the first has its new cookie and
   then refreshes with that, instead of presenting the already-replaced token (the server has no grace window, so that would revoke the family and
   sign every tab out). The 409 retry remains for races that get through anyway. **A session is tied to the sign-in that started it.** The client keeps an **epoch**, bumped whenever the identity context changes: a session
   ends, somebody signs in, a refresh turns out to belong to a different account, or the start-up refresh times out. A refresh that began under an
   older epoch is discarded when it answers (success or failure), so it cannot bring a signed-out session back, replace the user who signed in since,
   or end their session. A refresh whose answer is a **different account** than the one on screen (another tab signed in as somebody else) ends the
   session in this tab instead of carrying on as the other person. The HTTP interceptor takes the epoch when a request starts: if it has changed
   when that request's 401 arrives, the request is **neither refreshed for nor replayed**: a replay would run it with the *next* user's token (an
   upload nginx buffers for seconds would then run as the wrong person), and a refresh would sign a signed-out client back in with a cookie that may
   still be live. **A request that carried no token** (made after sign-out while the page was still on screen: a status poll, a question) is
   treated the same way: there is no session to renew, so its 401 is just an error. Only start-up begins a session from the cookie. The chat
   stream client follows the same rules, and a **second** 401 (on the replay) ends the session only if the epoch is still the one the request
   started under, so a slow replay of an earlier user's request cannot end the next user's session. The start-up refresh has a 10-second timeout:
   a server that accepts the connection and never answers gives the login page, not a blank one.
3. **401 recovery in the interceptor** (`authInterceptor`): the first 401 of a request refreshes and replays the request **once**. A request that
   failed because it carried a token that has since been replaced is replayed with the new one and does **not** start another refresh (ten requests
   failing together cause exactly one refresh; one that fails a moment later does not cause a second). A second 401 ends the session and goes to
   `/login`. Login, refresh and logout are never touched or replayed.
4. **The bearer header only goes to this app's own `/api/`.** `isSameOriginApiUrl` parses the URL the way a browser will; `//evil.test/api/x`,
   `\\evil.test/api/x`, `https://evil.test/api/x`, `/apix` and `/api/../x` are all refused. The header is built in exactly two places, the
   interceptor and the chat stream client (which cannot use the interceptor because it uses `fetch`); a test fails if a third appears.
5. **Interceptor order** is correlation id, then error mapping, then auth (outermost first), so the auth interceptor sees the raw
   `HttpErrorResponse` it needs, while everything outside it receives an `ApiError` (server `detail`, stable `code`, correlation id, field errors,
   `Retry-After`; never the request URL, headers or body, so a message that reaches the screen cannot carry a token or a password).
6. **`returnUrl`** after sign-in is accepted only as an in-app path: it must start with exactly one `/`; control characters (browsers strip tabs
   and newlines out of URLs, so `/<TAB>/evil.test` becomes `//evil.test`), backslashes, schemes and `/login` itself fall back to `/`.
7. **Guards and `has-role` are usability only.** `canMatch` guards keep a lazy chunk from being downloaded by someone who may not use it:
   `/admin/**` needs the Admin role, so a Viewer never downloads the admin pages (a build test checks they are in a separate chunk, not the
   initial one). A signed-in user with the wrong role goes to a "not allowed" page, a signed-out one to the login page. Every screen still handles a
   401, 403 or 404 from the server; the Viewer e2e test shows the **API** answering 403 to a Viewer's token. `has-role` reads the role through an
   injection token (`CURRENT_ROLE`) that `shared/` defines and the app provides, because `shared/` may not import `core/`.
8. **Logout clears local state first, and at once** (before the request, which has an 8-second limit: a black-holed network must not leave the
   user looking signed in), **and says so when the server was not reached**: the result tells whether it was. **The screen leaves with the session:** the shell goes to the login page straight away instead of after
   the answer, because a page left up for the length of a slow request keeps polling and keeps offering a question box (what it sends then has no
   token, see above); the login page shows the warning when the answer, or the time limit, arrives. (The cost: a reload or a closed tab in the few milliseconds before the
   request reaches the server cancels it, as closing the tab always could, and the cookie stays valid; the e2e test therefore waits for the server's
   answer before it reloads.) **Sign-in waits for the sign-out request** (`AuthSession.signingOut`, at most the 8-second limit; the login page says so and
   the form cannot be submitted): the server's answer deletes the refresh cookie, and one that arrived after the next person's sign-in would delete theirs.
   And `redirectToLogin` yields to a navigation to `/login` that is already under way (the shell's, with the login chunk still loading), so a late failure
   cannot send the user there a second time with the page they just left as `returnUrl`. If the server was not reached, the HttpOnly refresh cookie is still valid for up to 7 days and on a shared computer the next
   page load would restore this user, so the login page shows a warning with a "try signing out again" button until a sign-out reaches the server.
   Changing a role (Admin)
   rotates the target's security stamp, so the confirmation dialog says the person is signed out of every session, with a stronger warning when it
   is the Admin's own account.

## Found in review (and fixed)

- **BLOCKER: the chat store outlived the user.** It was provided in a route's `providers`; Angular keeps a route injector for the life of the app unless
  asked to clean it up, so after a session ended and another user signed in on the same tab, `/chat/<id>` showed the first user's conversation without
  asking the server (which would have said 404), and a streaming answer kept running after leaving `/chat`. The unit test had only torn down the
  `TestBed`, which the app never does. The store is now provided by a routed **wrapper component** (`ChatShell`), so it dies when the user leaves the chat
  area or the session ends; two tests on the real route table (sign out and sign in as another user; leaving `/chat` aborts the request) fail against
  the old design. Nothing else uses a route-level provider.
- A refresh finishing after sign-out, two tabs refreshing together, a start-up refresh with no timeout, and a sign-out that failed silently: the
  decisions above. **Round 2** (both reviewers, reproduced in the production build) found that the first fix tied a refresh only to *sign-out*: a late
  start-up refresh still overwrote a later sign-in (the 10-second timeout made that reachable), a late 401 after a failed sign-out started a refresh
  that signed the client back in, a request made for one user was replayed with the next user's token, and a refresh could switch a tab to another
  account. The epoch above is the one root cause for all of them; each has a test that fails without it. **Round 3** (both reviewers, reproduced in the production build) found the epoch covered only requests that
  began *before* a session ended: a status poll or a question started *after* sign-out, while the page still waited for a slow sign-out, had no token,
  got a 401 and refreshed with the still-live cookie, which signed the client back in. Fixed by never refreshing for a request that carried no
  token, leaving the page at once, and guarding the second-401 `expire()` with the epoch. A discarded answer's `Set-Cookie` is still applied by the
  browser: a late refresh answer can leave its cookie in the jar after somebody else signed in, and a late logout answer deletes the current cookie.
  The account check turns the first into a clean sign-out and the second into a sign-out at the next 401; no data crosses accounts. **Round 4** (both reviewers) found the fixes' own edges: the nginx limit counted POST only, so any other method walked round it
  (ADR-008); a late refresh failure redirected over an explicit sign-out whose login page was still loading; and a sign-in could overlap a slow
  sign-out whose answer would delete the new cookie. An id from the address bar (`/chat/:id`, `/folders/:id`) is checked as a GUID before it goes into an API path (the generated client
  interpolates it as it is).

## Verified how

Unit tests with `HttpTestingController` for every rule above, each checked by deliberately breaking the code and watching tests fail (the
same-origin check, the single flight, the admin route guard). Nine Playwright tests ran for real in Chromium against the .NET API on LocalDB
and the Angular dev server: sign-in and `returnUrl`, a wrong password, a reload restoring the session, sign-out, no token in storage, the
cookie flags, a Viewer and a Manager refused, an Admin reaching the admin pages with real data. One of those runs hit the API's login limit (10 a
minute); the screen showed "try again in 60 seconds" from the real `Retry-After`, which is the 429 path working.

## Consequences and limits

- **Another tab is not told** about a sign-out or a session end (no `BroadcastChannel`). It finds out on its next call: the refresh fails and it
  goes to the login page. (Refreshing is coordinated across tabs by the Web Lock above; sign-out is not.) Where the browser has no Web Locks the
  single flight per tab is all there is.
- A refresh that hangs (a server that accepts the connection and never answers) holds the Web Lock until the browser gives up the connection (nginx's
  60-second `proxy_read_timeout`); other tabs' refreshes wait behind it, and the interceptor path has no timeout of its own. The flight is not aborted:
  aborting after the server has rotated the token would lose the new cookie and the next refresh would look like reuse.
- The token is refreshed **on a 401**, not shortly before it expires. The first request after 15 minutes of inactivity is therefore sent twice.
- A file upload that gets a 401 is sent again after the refresh (the body is replayed).
- `has-role` and the guards can be bypassed in the browser's tools; they were never meant to be a control.
- There is no "stay signed in on this device" choice and no inactivity timeout: the session ends when the refresh family does (7 days since
  last use, 30 days absolute: ADR-002).

## Alternatives considered

- **Keep the access token in `sessionStorage`** so a reload does not need a refresh: readable by any script on the page, so one XSS would take
  it. In memory plus a refresh on start-up costs one request per load.
- **Refresh on a timer before expiry:** more requests, and a hidden tab would keep rotating the cookie for nothing; recovering on 401 is simpler
  and the single flight makes it safe.
- **A `BroadcastChannel` for cross-tab sign-out:** a nicer experience, not needed for the milestone; recorded above.
