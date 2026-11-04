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
   minutes. **Counting is atomic and happens before the password is checked:** each attempt first claims one of the five
   slots with a single `UPDATE ... WHERE` (only while the account is unlocked and under the limit), so at most five guesses
   are ever evaluated per lock cycle however many requests arrive together (Identity's own read-modify-write counter lost
   its concurrency races: 30 parallel guesses gave 24 server errors and a lock-out after about 80 guesses). The attempt that
   takes the last slot and fails starts the lock-out; a success resets the counter.
   Failures never reveal whether an email exists: unknown email, wrong password and locked account return the same 401 and
   perform the same reads, writes and password hash (measured on SQL Server: medians within noise of each other, where
   there was a consistent 30 ms gap before).
   *Accepted trade-off:* the lock-out is per account, so a determined attacker can still keep password sign-in locked for
   an account whose session lapsed. Mitigations in place: the per-address login limit, no refresh dependency on passwords,
   and (planned with the M4 admin pages) an Admin unlock / password reset. See `PROGRESS.md`.
6. **Cookie endpoints** (`refresh`, `logout`) refuse a browser request whose `Origin` is neither the API's own origin nor
   in `Cors:AllowedOrigins`, as a second layer next to SameSite=Strict.
7. Login and refresh are rate limited per client address (429 + `Retry-After`), in addition to the per-account lock-out.

## Consequences

- Role and permission changes are effective on the next request, not after 15 minutes.
- A stolen refresh token is detected the first time either party uses it after the other, and dies at the session cap
  at the latest.
- Logout ends the refresh family but not the access token already in flight (at most 15 minutes, stateless by design).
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
