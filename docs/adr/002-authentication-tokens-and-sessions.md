# ADR-002: Short-lived JWT access tokens, rotating refresh cookie, immediate revocation

- Status: Accepted
- Date: 2026-11-04
- Milestone: M1

## Context

Spec 4.1 and component 13 require a 15-minute access token kept in memory by Angular, and a 7-day refresh token in an
HttpOnly + Secure + SameSite=Strict cookie that is rotated, stored hashed and grouped in a family, with logout revoking
it and reuse of an old token revoking the family. A plain JWT cannot be revoked, which is a problem for an RBAC system:
if an Admin demotes a user, that user would keep their old role for up to 15 minutes.

## Decision

1. **Access token:** JWT, HS256, 15 minutes, claims `sub`, `email`, `name`, `role`, `sstamp`, `jti`. The signing key comes
   from configuration (user-secrets or `.env`), must be at least 32 bytes and must not look like a placeholder, otherwise
   the API **refuses to start**. Validation pins issuer, audience, lifetime (30 s skew), signature and the single
   algorithm HS256 (so `alg: none` and algorithm swaps are rejected).
2. **Refresh token:** 32 random bytes, base64url, **stored only as a SHA-256 hash** (the value is 256 bits of randomness,
   so an unsalted hash is sufficient). It is delivered only in the cookie `documind_refresh`
   (`HttpOnly; Secure; SameSite=Strict; Path=/api/auth`) and never appears in a response body.
3. **Rotation and reuse detection:** every refresh replaces the token (same family). Presenting a token that was already
   replaced revokes the **whole family** and writes `auth.token_reuse_detected`. Tokens revoked by logout are rejected
   without raising that alarm. Rotation uses an optimistic-concurrency `rowversion`, so two parallel refreshes of one
   token cannot both succeed; the loser gets **409** (`Auth.RefreshConflict`) and the endpoint does **not** clear the
   cookie, because the winner's response carries the live one. Only a definitively dead token (unknown, expired, revoked,
   reused) clears the cookie. A refresh of a token nobody issued is rejected without an audit row (an anonymous caller must
   not be able to grow the audit table).
   **Absolute session cap:** rotation extends a token by 7 days but never past `FamilyStartedAt + Auth:MaxSessionDays`
   (default 30). Without it a stolen token used at least once a week would never expire. When the cap is reached the family
   is revoked and the user signs in again.
4. **Immediate revocation (security stamp):** every authenticated request compares the token's `sstamp` claim with the
   user's current ASP.NET Identity security stamp (one indexed lookup). The claim is a **SHA-256 fingerprint** of the stamp,
   never the stamp itself (the client can read its own token). Changing a role rotates the stamp and revokes the user's
   refresh tokens, so the old role stops working at once. Cost: one query per request.
5. **Lock-out** (5 failures, 15 minutes) stops password sign-in only. It does **not** stop refresh and does not end a
   session already issued: lock-out exists to stop password guessing, refresh tokens are 256-bit secrets, and otherwise
   anyone who knows an email (the demo admin's is public) could keep that user signed out by failing logins every fifteen
   minutes.
   **Every attempt does the same expensive work in parallel; only the cheap bookkeeping takes turns.** In order:
   (a) a locked account is refused at once, without queueing (a dummy hash is burned so it costs what a real check costs);
   (b) the password hash is verified **outside** the gate, so simultaneous attempts hash in parallel exactly as they do for an
   unknown email or a locked account; (c) the attempt then takes its turn on the account (`LoginAttemptGate`, in-process,
   per account; a turn is a few milliseconds of SQL), **re-reads the lock**, and acts on the hash result only if the account is
   still open: a success resets the counter, a failure is counted by ONE atomic `UPDATE` that becomes the lock-out when the
   count reaches five (all right-hand sides read the old row, so count and lock cannot disagree). If the lock was set while the
   attempt was hashing, its result is discarded and it is refused as locked, even when the password was right.
   So the fifth failure sets the lock before the sixth attempt can act: **at most five guesses get an answer per lock cycle
   in one API process (with several instances the budget can exceed five by at most the number of instances, see Scope below),
   however many requests arrive together** (the
   others are hashed but their outcome is never used or revealed), a burst of
   parallel *correct* logins is served one by one (all succeed, nobody is locked), and a refused attempt never starts a
   lock-out. Nothing is reserved in advance, so a request that is cancelled or crashes mid-flight leaves no half-used slot. Once
   an attempt has read the lock at its turn, the bookkeeping that follows, and the audit row that records it, ignore the request's
   cancellation token because the guess has then been acted on and counted. (The wait for the turn and that first read still
   honour it: an attempt aborted there is hashed but never counted; nothing was revealed to anybody and nothing is left
   half-done.) An attempt that waits for its turn longer than `Auth:LoginQueueWait` (default 10 seconds, allowed 1 s to 60 s;
   a turn is a few milliseconds, so only a flood against one account gets there, and the floor keeps a burst of honest queued
   logins from being refused) is refused without acting and audited as `too_many_queued_attempts`; the client still gets the
   generic 401 (a different status would reveal that the email exists). The setting cannot raise the guess budget: at the
   smallest value 200 parallel guesses still got exactly five answers. A flood is *not* "refused at once": each flooding
   attempt hashes (CPU) and then queues for a few milliseconds, so the other attempts on that account wait in proportion to the
   flood. The per-address rate limit and the lock pre-check
   (locked accounts skip the queue) bound this; it is the same denial of service the lock-out itself allows (see the accepted
   trade-off below).
   History, because the first three designs were wrong and are worth remembering: (1) Identity's read-modify-write counter lost
   its concurrency races (30 parallel guesses gave 24 server errors and a lock-out after about 80 guesses); (2) claiming one of
   five slots *before* checking bounded the guesses but let overlapping correct logins (a double click, a retry storm) and
   cancelled requests lock the real owner; (3) holding the per-account turn *during* the hash fixed both, but made a pair of
   simultaneous wrong guesses against a real account take about 170 ms against about 90 ms for the same pair against an unknown or
   a locked account, which tells an attacker that the email exists and whether it is locked. All three are covered by tests that
   fail against those designs.
   *Scope:* the gate is per API process. With several instances each could act on one result at a time, so the budget can
   exceed five by at most the number of instances; the counter and the lock stay atomic in SQL Server.
   **Timing.** Failures never reveal whether an email exists: unknown email, wrong password and locked account return the same
   401 (same headers, same body) and each spends one password hash. They do NOT do identical database work: a locked account
   runs 3 statements and writes nothing, an unknown email 5 (the last write matches no row), an open account 5 (right password)
   or 6 (wrong password) plus its turn. That is the source of a small, measured, **accepted** residual. On a quiet machine,
   sequential medians over 300 interleaved samples were 83.8 ms (real account), 79.5 ms (unknown) and 76.0 ms (locked), a
   spread of about 8 ms (it was about 30 ms before the decoy work); a simultaneous pair measured 85 / 78 / 75 ms and 91 / 81 / 79
   ms in two quiet runs, and a spread of 13 to 16 ms in the guard test on a development machine (about 10 to 16 ms in all; it was 154 to 168 ms against 79
   to 88 ms when the hash ran inside the gate). The extra is the second attempt's few-millisecond turn plus noise. An attacker
   close to the server who sends many pairs could in principle use it, slowly: one real open account yields about two such
   samples per lock cycle, and the per-address rate limit allows ten logins a minute. Over a networked, TLS database (the compose
   stack) the extra round trips may widen it; that was not measurable here (no Docker).
   **These are idle-machine figures.** With the API and SQL Server sharing a CPU-contended host (3 to 8 busy cores of 6) a pair
   differed by 100 to 250 ms between the three cases: every statement is slower and only the existing-account path serialises
   the pair's two turns, so the gap grows with load. That is accepted for M1 (the deployment isolates the containers, and the
   attacker would have to be near the server and send many pairs) and recorded as a known gap. If it matters, the remedies are
   equal statement counts on all three paths, or a response-time floor for failed logins; a floor leaks again once the host is
   saturated, so it narrows the gap rather than closing it.
   `LoginTimingTests` is the regression guard: it asserts that the spread of the three medians of 10 simultaneous pairs stays
   within max(35% of their median, 40 ms), retries the whole measurement once, and runs alone (an xUnit collection with
   parallelism disabled). It is a relative comparison, so it holds on slow hardware (on a single-core machine the pair
   serialises for all three cases alike). It would catch the held-gate design (+90%) but not a regression of a few tens of
   milliseconds. Its margin on a normal development machine is moderate (spreads of 13 to 16 ms against 40 allowed, one first attempt
   that needed its retry) and on a CPU-saturated machine it can fail for real (the contended-load gap above showing itself, not
   noise): a failure means "re-run on a quiet machine", and a repeated failure there is a regression.

   **Password upgrade and concurrency stamps.** The password is verified with `IPasswordHasher` directly, not
   `UserManager.CheckPasswordAsync`, which rewrites the whole tracked user row (and rotates the security stamp) when a hash needs
   upgrading; outside the gate that stale row could erase a lock set meanwhile. An upgrade (a hash made with weaker settings than
   today's) is computed and written AFTER the turn, only for an attempt that was acted on (open account, right password: its 200
   is visible anyway, whereas computing the new hash earlier would make a discarded correct guess the slowest of a burst and
   reveal the password). It writes the hash and the concurrency stamp only, conditional on the stored hash being unchanged, and
   never the security stamp, so no session ends. Every write to the counter, the lock or the hash also replaces the row's
   `ConcurrencyStamp`, so a stale `UserManager` write elsewhere (a role change that loaded the user a moment earlier) fails with
   a concurrency error, which the role change answers with 409, instead of silently erasing a lock. (The role change runs in a
   Serializable transaction, so in production a concurrent writer normally blocks or becomes a deadlock victim, also a 409; the
   stamp is the second layer.) A test per write (failure count, success reset, upgrade) proves a stale copy is refused.
   The dummy hash that unknown emails and refused attempts verify against is made by the REGISTERED hasher, once, when the host
   starts (a failure stops the host rather than breaking later logins), so it carries the configured cost. The iteration count
   is not an operator setting (nothing configures `PasswordHasherOptions`); raising it is a code change, after which each
   account's stored hash is upgraded on its owner's next login. Until then such an account verifies faster than the new-cost
   dummy (measured at 300,000 iterations: 88 ms for a real account still on 100,000, 206 ms for an unknown email), a window
   rather than a permanent gap (a dummy fixed at the default would have left every real account six times slower or faster).

   **Client aborts.** A browser that cancels a request mid-query makes SqlClient report the cancelled command in a few shapes,
   found by probing real aborts: a `SqlException` whose errors are all client-side cancellation errors (number 0, class below 20:
   "Operation cancelled by user") or error 3980 ("the batch is aborted ..."), which the SERVER raises (so it is not true that every
   server error has a positive number); a bare `InvalidOperationException("Operation cancelled by user.")`; or an
   `OperationCanceledException`. EF Core wraps these in a `DbUpdateException` or an `InvalidOperationException`.
   `ClientAbortedExceptionHandler` answers such a cancellation quietly (label 499, Debug log with no exception content) but only
   when the request really was aborted, looking through the wrappers (`DbCancellation`). Any other fault stays an error even if it
   coincides with an abort: a killed session (596, class 21), a timeout, an unreachable server and a lock timeout (1222) are not
   cancellations, and a deadlock becomes a 409 with a Warning through `ConflictExceptionHandler` (when the victim was a read
   query EF Core's own Query category may add an Error line; only an Admin race can trigger that). Two more places used to turn an
   abort into an Error log and are fixed: the JwtBearer handler and EF Core's own "An error occurred using a transaction" line
   (its category is silenced like `Update` and `Command`; a real failure still surfaces as the exception and is logged where it is
   handled). The session check on every authenticated request is a database read of the user's row inside the JwtBearer
   handler, and an exception escaping that handler is logged by JwtBearer at Error before any exception handler can classify
   it. The read stays cancellable (a client that goes away frees its pooled connection at once: an abandoned check that cannot
   be cancelled keeps the connection until the row is free, so during a database stall a burst of abandoned requests drains the
   pool and other users' requests fail, measured 201 of 300 as 500; the row-lock form of this stall exists only when the database has
   read-committed snapshot OFF, as the compose database does (see ADR-005); other stalls, such as a schema lock or a slow server, hold reads too), and the cancellation is caught
   INSIDE the event, only when the request really was aborted and the exception really is a cancellation; the log then records the
   aborted request as a 401, not a 499 (nothing keys on that 401: there is no audit write and no counter on a failed bearer
   check). Tests cancel a real save, a real transaction and a real authenticated read blocked inside SQL Server (and require the
   aborted requests to end as 401, so a catch that let one through as signed in would fail), prove that abandoned checks stuck on
   one user's row do not starve another user's requests (a pool of 6), and prove that a real SQL Server fault (error 1222) raised
   after the client had gone stays a 500 with an Error. With a session check that the test controls, a database fault (whether or
   not the client has gone) and a cancellation that did not come from the client must each stay a 500 with an Error, never a quiet
   401: they pin the two conditions of the catch (`SessionCheckFaultTests`). Tests that assert log lines are only as strong as the
   lines that reach their sink, so the host does not take over Serilog's process-wide static logger (`preserveStaticLogger`);
   before that, a logger the framework created while the static one belonged to another test host (or had been closed by one)
   wrote to a logger without this host's sinks, and "no Error was logged" assertions could pass for the wrong reason
   (`LogIsolationTests`). A real process has one host, so production is unaffected.
   Soft spots, accepted: a cancel that lands just before a real fault of another kind leaves an error list that is only the
   cancellation, so the fault is reported as one (an attacker cannot cause the fault); a client-side number-0 error of another kind
   (an authentication failure, say) that coincides with an abort would be filed as a cancellation and logged at Debug; and SqlClient's
   messages are localised, so on a non-English UI culture the bare-exception shape (matched on its whole English text) is not
   recognised and falls back to an ordinary Error log, which is the safe direction. Aborted heavy ADMIN list reads
   (`/api/admin/users`, `/api/admin/audit`) sometimes ran about 25 s on LocalDB because SQL Server queued them for a memory grant
   and did not interrupt the wait; this is pre-existing, admin-only and was not seen for ordinary reads. It is recorded as a known
   gap to re-check on a TCP SQL Server (`PROGRESS.md`). A SUSTAINED flood is not answered by the cancellable check: with about 800
   aborted authenticated reads per second against one locked row (60 workers) the pool still filled up on LocalDB and other users
   got 500 after the 15 second pool timeout (a burst of 300 abandoned reads did not). Only login and refresh are rate limited; a
   limit or concurrency cap on authenticated endpoints belongs in the threat model (M7), and the scenario needs a signed-in client
   and a stalled row.

   **Accepted trade-off and break-glass.** The lock-out is per account, so anyone who knows an email can keep password sign-in
   locked for it with five requests per fifteen minutes (the per-address login limit does NOT prevent this: it allows ten per
   minute). Existing sessions are unaffected, and an Admin unlock / password reset was planned with the M4 admin pages and is still not built
   (`PROGRESS.md`, threat model R1). *Break-glass until then:* an operator clears a lock with one statement,
   `UPDATE AspNetUsers SET LockoutEnd = NULL, AccessFailedCount = 0 WHERE NormalizedEmail = '<EMAIL IN UPPER CASE>'`.
   The table has a filtered unique index, so run it with `SET QUOTED_IDENTIFIER ON` (`sqlcmd -I`); without it SQL Server
   refuses the update. This unlocks only: there is no break-glass for a stolen password, because nothing can change one.
6. **Cookie endpoints** (`refresh`, `logout`) refuse a browser request whose `Origin` is neither the API's own origin nor
   in `Cors:AllowedOrigins`, as a second layer next to SameSite=Strict.
7. Login and refresh are rate limited per client address (429 + `Retry-After`), in addition to the per-account lock-out.

## Consequences

- Role and permission changes are effective on the next request, not after 15 minutes.
- A stolen refresh token is detected the first time either party uses it after the other, and dies at the session cap
  at the latest.
- Logout ends the refresh family but not the access token already in flight (at most 15 minutes, stateless by design). For
  the same reason an access token issued just before the session cap can outlive it by up to 15 minutes.
- Two browser tabs refreshing at the same moment: the loser gets 409 and keeps the winner's cookie; if the winner had
  already committed, the loser's request looks like reuse and revokes the family (strict rotation, no grace window). The
  Angular client in M4 must refresh through a single flight and retry once on 409.
- Expired refresh-token rows accumulate until a purge job exists (tracked in `PROGRESS.md`).

## Alternatives considered

- **Opaque server-side session tokens only:** simplest to revoke but needs a lookup for every token and loses the
  stateless access token the spec asks for.
- **Revocation list of `jti`:** equivalent cost to the stamp check but needs a store that grows with every token.
- **Asymmetric signing (RS256/ES256):** useful when other services verify tokens. Only this API does, so a symmetric key
  is simpler; the algorithm is pinned either way.
