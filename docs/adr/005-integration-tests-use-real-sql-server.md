# ADR-005: Integration tests run against a real SQL Server

- Status: Accepted
- Date: 2026-11-04
- Milestone: M1

## Context

The API integration tests (spec 8) need a database. The behaviour worth testing depends on SQL Server itself: the real
migrations, unique indexes, case-insensitive collation (folder names), the `rowversion` token that makes refresh rotation
safe under concurrency, ASP.NET Identity's tables, and serializable transactions. EF Core's InMemory provider and SQLite
differ on all of these. The development machine has no Docker Desktop yet (needed from M2), but SQL Server LocalDB is
installed.

## Decision

1. Integration tests use **a real SQL Server, never a stand-in**. The test host resolves one in this order:
   `DOCUMIND_TEST_SQLSERVER` (a connection string), then Windows **LocalDB**, then a **Testcontainers** SQL Server (Docker,
   the same image tag as `docker-compose.yml`).
2. **Every test class gets its own throw-away database**, created and migrated with the real migrations at start-up and
   dropped afterwards. Classes run in parallel; tests inside a class run in sequence.
3. Where none is available the SQL Server tests are **skipped with the reason printed**. CI sets
   `DOCUMIND_REQUIRE_SQLSERVER=1`, which turns "none available" into a **failure**, so CI cannot go green with the API
   suite silently skipped.
4. Unit tests (Domain, Application, Architecture) never touch a database; handlers are tested against list-backed fakes.
5. Test secrets (signing key, passwords) are random per run; nothing in the tests is a usable credential elsewhere.
6. `WebApplicationFactory` is not reliable when **several factories start at once** or when **a host fails fast**:
   it finds the host through a process-wide diagnostic listener (settings of one factory can land on another, so host creation
   is serialized by a lock) and, if start-up fails, it can surface an `ObjectDisposedException` from its own entry-point thread
   instead of the validation error (the lock does not remove this). So: tests never assert on the *message* of a failed
   `WebApplicationFactory` start. Configuration guards are tested on the option validators directly and on a plain generic
   host (`HostBuilder` + `AddInfrastructure`), which has no entry-point thread; the factory is used only to prove "starts" and
   "does not start". Serilog's request logging is wired to the host's own logger, and the host does not assign itself to
   Serilog's process-wide static logger (`preserveStaticLogger`), so tests that capture logs do not see each other's events and
   the framework's own log lines of one host cannot be lost to another host's logger (`LogIsolationTests`).

Note on lock behaviour: a database created by EF Core's own `MigrateOnStartup` (the SQL Server provider issues
`READ_COMMITTED_SNAPSHOT ON`) behaves differently from the throw-away test databases and from the compose database (a plain
`CREATE DATABASE`, read-committed snapshot (RCSI) off): with RCSI on, readers do not wait for writers' row locks. (This is the
database option `READ_COMMITTED_SNAPSHOT`, not `ALLOW_SNAPSHOT_ISOLATION`.) The tests that hold a lock from a second connection
(client-abort tests) rely on RCSI being off, which is how the test databases are created.

## Consequences

- A change that breaks a migration, an index or a concurrency rule fails here, not in production.
- The suite needs LocalDB, Docker or a server connection string. The skip message says so.
- LocalDB is Windows-only; Linux and macOS developers and CI use Testcontainers.
- Per-class databases cost about a second each; the whole suite takes under a minute.

## Alternatives considered

- **EF Core InMemory:** fast but not relational: no unique indexes, no transactions, no `rowversion`. It would have passed
  tests that production fails.
- **SQLite in memory:** relational, but its collation, types and concurrency model differ from SQL Server's.
- **A shared database for the whole run:** faster, but tests would depend on each other's data.
