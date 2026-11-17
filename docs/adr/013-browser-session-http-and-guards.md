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
8. **Logout clears local state even when the call fails** (a dead network must not leave the user looking signed in). Changing a role (Admin)
   rotates the target's security stamp, so the confirmation dialog says the person is signed out of every session, with a stronger warning when it
   is the Admin's own account.

## Verified how

Unit tests with `HttpTestingController` for every rule above, each checked by deliberately breaking the code and watching tests fail (the
same-origin check, the single flight, the admin route guard). Nine Playwright tests ran for real in Chromium against the .NET API on LocalDB
and the Angular dev server: sign-in and `returnUrl`, a wrong password, a reload restoring the session, sign-out, no token in storage, the
cookie flags, a Viewer and a Manager refused, an Admin reaching the admin pages with real data. One of those runs hit the API's login limit (10 a
minute); the screen showed "try again in 60 seconds" from the real `Retry-After`, which is the 429 path working.

## Consequences and limits

- **Another tab is not told** about a sign-out or a session end (no `BroadcastChannel`). It finds out on its next call: the refresh fails and it
  goes to the login page.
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
