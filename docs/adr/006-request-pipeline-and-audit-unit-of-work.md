# ADR-006: A guard around every handler, and audit rows saved with the change they describe

- Status: Accepted
- Date: 2026-11-04
- Milestone: M1

## Context

Use cases are plain handlers behind `ICommandHandler` / `IQueryHandler` (spec 4.2). Authorization on the endpoint alone
means a future endpoint, background job or internal tool route that calls a handler directly can bypass it, and validation
in each endpoint means a handler can receive unvalidated input. Spec component 19 wants every auth and permission event
audited, and an audit row that can be lost while the change it describes succeeds is worth little.

## Decision

1. **Every handler is wrapped in a decorator** registered by `AddHandlersFromAssembly`. Before the handler runs it checks
   the request type's attributes (`[RequiresRole(...)]`, `[RequiresAuthentication]`) against `ICurrentUser`, then runs
   every FluentValidation validator. Authorization is checked **before** validation, so an unauthorized caller learns
   nothing about the input rules. A request type without either attribute is anonymous on purpose (login, refresh, logout).
   An empty role list matches nobody, so a mistake fails closed.
2. **Structural tests over the real Application assembly** fail when a use case is added without declaring who may run it,
   when the set of admin-only use cases changes unexpectedly, or when a request that takes input has no validator.
3. The endpoint layer keeps its own policies (`RequireAdmin`, the folder policies, a default-deny fallback). The two layers
   are deliberately redundant: either alone would be enough.
4. **`IAuditTrail.Record` only stages a row** in the current unit of work; the handler's single `SaveChangesAsync` commits
   the change and its audit row together. Handlers that go through ASP.NET Identity (which saves by itself) wrap the work
   in an explicit transaction, serializable where a count-based rule must hold (the last Admin cannot be demoted).
5. **The actor of an audit row is whatever the entry says, never guessed from the caller.** A signed-in Viewer who posts
   to the anonymous login route for an unknown email is not blamed for the failure. Text that an anonymous caller types
   (the login email) is masked and its domain restricted to letters, digits, dots and hyphens, so it cannot forge fields or
   markup in a row an Admin reads. A refresh with a token nobody issued writes no row at all.
6. **Races are conflicts, not crashes.** A unique-index violation, a deadlock victim or an optimistic-concurrency loss (two
   admins creating the same folder, a double-click, a logout racing a refresh) is mapped to **409** by one exception handler
   (`DbConflict`). Logout and family revocation retry from fresh data when they lose the concurrency check, so the session
   really ends; a failed login attempt is counted with atomic statements (ADR-002) rather than a read-modify-write.
7. **Concrete handler classes are not registered as services**: only the guarded interface is resolvable, so nothing can inject
   `LoginCommandHandler` directly and skip the authorization and validation decorator.
8. Audit details are built from ids, counts and masked values. Email addresses are masked (`r***@example.com`), and no
   password, token or IP address is recorded.

## Consequences

- A new handler is protected by default and fails a test if it is not.
- Decorators resolve their validators and `ICurrentUser` from the DI scope, so any host that registers handlers must also
  register `ICurrentUser`.
- Audit write failures roll back the change for folders, grants and refresh tokens. For user creation and role change the
  explicit transaction gives the same guarantee.
- The failed-login audit row is saved on its own (there is no other change to commit with it).

## Alternatives considered

- **MediatR pipeline behaviours:** MediatR v13+ is commercial and banned by the project rules; the custom decorator is about
  60 lines.
- **Endpoint/MVC filters only:** do not protect handlers reached any other way.
- **Writing audit rows in a separate transaction:** simpler, but allows "change committed, audit lost".
