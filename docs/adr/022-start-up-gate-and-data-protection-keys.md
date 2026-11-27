# ADR-022: Start-up database gate and persisted data-protection keys

- Status: Accepted (M7)
- Date: 2026-11-27
- Milestone: M7

## Context

The first Docker run (M4 close-out) found two small defects in the API container.

1. **Start-up race.** Hosted services start in registration order. `DatabaseInitializerHostedService` (migrations and demo seed, `Database:MigrateOnStartup`) is registered last in
   `AddInfrastructure`, after the outbox dispatcher, the stuck-document sweeper, the audit retention job and the broker consumer. Those jobs therefore started first and ran against a database whose
   tables did not exist yet: `OutboxDispatcherJob` logged two `SqlException` errors (Invalid object name) until the migrations finished. Moving the registration would be fragile: the initializer must still
   run after the options guards (`ValidateOnStart`), which the order of registration also decides.
2. **Data-protection keys.** ASP.NET Core logged its "keys stored in a location that may not be persisted" and "no XML encryptor" warnings at start-up. The key ring defaults to a folder in the container's
   user profile and is lost when the container is recreated.

## Decision

1. **A `DatabaseReadiness` gate** (singleton, `Infrastructure/Persistence`). `DatabaseInitializerHostedService` runs the initializer and then calls `MarkReady()`; if the initializer throws it calls
   `MarkFailed()` and rethrows (the host does not start). `OutboxDispatcherJob`, `StuckDocumentSweeperJob`, `AuditRetentionJob` and `IngestionStatusConsumer` call `WaitUntilReadyAsync(stoppingToken)` before
   their first round and end quietly when it returns `false` (start-up work failed, or shutdown while waiting). When migrations are off and nothing is seeded the initializer returns at once, so the gate opens
   immediately and the jobs are not delayed. The jobs still start first (they only wait), so nothing about the start order or the options guards changes. No new dependency, nothing in Application or Domain.
2. **`DataProtection:KeysPath`** (`DataProtectionKeysOptions`, Api). Empty (the default) keeps the framework default. When set it must be an absolute path (validated at start-up) and the key ring is a
   `FileSystemXmlRepository` on that folder, applied lazily like the other options. In `docker-compose.yml` the api gets `DataProtection__KeysPath=/data/keys` and a **named volume `api-keys`** mounted there;
   `backend/Dockerfile` creates `/data/keys` owned by the non-root user with mode 0700. `scripts/check-compose.py` asserts that only the api mounts that volume.

## What depends on data protection (checked)

Nothing the application itself does. Searched the backend for `IDataProtector`, `IDataProtectionProvider`, antiforgery services or `UseAntiforgery`, cookie authentication, `SignInManager`, Identity token providers
(`AddDefaultTokenProviders`, `GenerateUserTokenAsync` and similar) and `TempData`/session: none. Access tokens are JWTs signed with `Jwt:SigningKey`; context tokens are signed with `Tools:ContextTokenKey`; the refresh cookie is
an opaque random value whose SHA-256 is stored in the database (`RefreshTokenSecret`), not a protected payload; `[IgnoreAntiforgeryToken]` on the upload endpoint is only metadata (no antiforgery middleware runs). The key ring is
created because `AddAuthentication` registers data protection and the framework initialises the ring at start-up (that is when the warnings appear; not confirmed in a running container here). So losing the keys today loses nothing; persisting them is cheap, removes the warning about
persistence and means any future use (Identity token providers, protected cookies) does not silently invalidate everything on a container recreate.

## Consequences

- The jobs wait for the whole start-up database step, including the seed, not only the migrations (one gate, simpler). A failed or cancelled start-up never opens the gate.
- **The keys are plain XML on the volume.** The "no XML encryptor configured" warning remains: encrypting the ring needs a certificate or a platform key store that the container does not have. Whoever can read the
  `api-keys` volume can unprotect what the ring protected, so the volume belongs to the api only (the checker enforces it), the folder is 0700, and the keys must never be copied into the repo or an image layer
  (the path is outside the repo and the volume is mounted over an empty image folder). Docker volumes are root-readable on the host: treat that like the other volumes (SQL Server data, uploads). If the ring ever protects
  something sensitive, add `ProtectKeysWith...` with a certificate (a new ADR).
- With a bind mount or a volume that the non-root user cannot write, the key ring cannot be created and the first use of data protection fails; the named volume copies the image folder's ownership on first use.
- Not verified end to end: Docker does not run on the development machine here, so the volume wiring is checked by `check-compose.py` and by tests that start the real host with a key folder (a key made by one host
  unprotects on a second host reading the same folder), not by a container recreate.
