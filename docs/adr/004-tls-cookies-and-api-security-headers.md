# ADR-004: TLS termination, the Secure cookie, and the API's own security headers

- Status: Accepted
- Date: 2026-11-04
- Milestone: M1

## Context

Spec 7 requires HTTPS. The M0 stack serves plain HTTP: nginx listens on 8080 (published as `127.0.0.1:4200`) and the .NET
API is also published directly on `127.0.0.1:5080`. M1 introduces the first `Secure` cookie (the refresh token) and the
first authentication data, so the TLS position has to be written down.

## Decision

1. **Local development runs over `http://localhost`.** Browsers treat `localhost` as a secure context and accept `Secure`
   cookies there (Chrome, Edge and Firefox; Safari does not). The refresh cookie is `Secure` always, including locally,
   so the production behaviour is what gets tested.
2. **TLS is terminated in front of nginx** (a reverse proxy, load balancer or ingress) in any real deployment. The stack
   itself does not carry certificates, because there is nothing to protect on a developer's loopback interface and a
   self-signed certificate would only train people to click through warnings. HSTS belongs to that terminator for the
   same reason; the API does not emit it over plain HTTP.
3. **The client address must be real all the way down, or the rate limit becomes one shared bucket.** The login and refresh
   limits are per client address. nginx overwrites `X-Forwarded-For` with the TCP peer, which is the Docker gateway when
   browsing locally and the TLS terminator in a real deployment, so behind a terminator **every client would look like the
   terminator and one abuser could lock everybody out**. When a terminator is in front of nginx, configure nginx's `real_ip`
   module (`set_real_ip_from <terminator network>; real_ip_header X-Forwarded-For; real_ip_recursive on;`, shown commented
   in `frontend/nginx.conf`) so nginx sees the real client first. This is an operational requirement of any deployment with
   a terminator; it is listed in the README and the M7 threat model. IPv6 clients are grouped by their /64, because one
   subscriber normally controls a whole /64 and could otherwise mint a new bucket per request.
4. **The API never trusts `X-Forwarded-*` by default.** Only networks listed in `ForwardedHeaders:TrustedNetworks` are
   believed, and only for `For` and `Proto` (never `Host`). Compose lists exactly one address: the frontend container,
   which has a fixed IP on a pinned `edge` subnet (`172.30.10.10/32`). nginx overwrites `X-Forwarded-For` with the real
   peer address, so a client cannot inject its own.
5. **The API sets its own security headers**, because it is reachable without nginx on `127.0.0.1:5080`:
   `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`,
   `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'`, `X-Frame-Options: DENY`, a restrictive
   `Permissions-Policy`, and `Cache-Control: no-store` on everything under `/api`. Every `/api` request body is capped at
   64 KB (413), overridable per endpoint through request-size metadata (the M2 upload will use it); nginx caps `/api/` at
   64 KB too. The `Server` header is removed.
6. **Hosts and origins are allow-listed:** `AllowedHosts` names the hosts the API answers to (no wildcard), CORS allows
   only the configured Angular origin with credentials, and every configured origin must be a plain origin (no wildcard,
   path or trailing slash) or the API refuses to start. nginx forwards the browser's `Host` **with its port**
   (`$http_host`), so the cookie endpoints' same-origin check matches the address you browse (`http://localhost:4200` or
   `http://127.0.0.1:4200`). The configured CORS origin is `http://localhost:4200`.
7. **The SQL Server link** uses `Encrypt=True;TrustServerCertificate=True` on the isolated `data` network (only the API and
   a one-shot init job are on it). Pinning the server certificate is deferred until Docker is available to verify it
   (see `PROGRESS.md`).

## Consequences

- Nothing in the repository needs certificates to run or to be tested.
- A deployment that skips the TLS terminator would send tokens in clear text; `docs/threat-model.md` (M7) lists this as
  an operational requirement, and the README states it.
- The fixed `edge` subnet can collide with an existing Docker network or VPN range on a developer machine; changing it
  means changing `docker-compose.yml` in two places, and `scripts/check-compose.py` verifies they agree.

## Alternatives considered

- **Self-signed TLS inside the stack:** extra moving parts (certificate generation, trust store, nginx config) for no
  protection on loopback.
- **Trusting a whole private range for forwarded headers:** simpler, but any container or the Docker host gateway could
  then spoof a client address and dodge the rate limit.
- **Relaxing `Secure` for development:** would let a plain-HTTP cookie bug reach production unnoticed.
