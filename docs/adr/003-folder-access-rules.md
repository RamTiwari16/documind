# ADR-003: Folder access rules (RBAC)

- Status: Accepted
- Date: 2026-11-04
- Milestone: M1

## Context

Spec component 3 gives three roles (Admin, Manager, Viewer) and per-user Read or Write folder grants, and requires: a
Viewer gets 403 on upload; a Manager can upload only to folders with Write access; a user without access gets zero
chunks; an empty allowed list returns nothing, never "everything". The spec does not say whether an Admin needs grants,
whether a Viewer can hold a Write grant, or what an unreadable folder looks like.

## Decision

One pure function, `FolderAccessPolicy.Evaluate(role, grant)`, is the only place that decides:

| Role | No grant | Read grant | Write grant |
|---|---|---|---|
| Admin | read + write | read + write | read + write |
| Manager | nothing | read | read + write |
| Viewer | nothing | read | read (never write) |

1. **Admin has implicit access to every folder.** An Admin can grant themselves anything anyway, so requiring rows would
   only add steps. Admin access is therefore also what the chat pipeline passes as allowed folders for an Admin.
2. **Effective write needs role Manager (or Admin) and a Write grant.** The rule is evaluated at request time, so demoting
   a Manager takes effect immediately even though their Write row still exists. Granting Write to a Viewer is rejected
   with 400 when the grants are set, so the mistake is visible rather than silently inert.
3. **Deny by default.** No grant, an undefined role or an undefined level mean no access. The "my folders" query starts
   from the caller's grants, so with no grants the result is empty, never all folders.
4. **No existence oracle.** A folder the caller cannot read answers **404**, identical to a folder that does not exist
   (same status, code, title and detail). A readable folder without write access answers **403**. Folder-scoped endpoints
   use the `CanReadFolder` / `CanWriteFolder` policies, handled by `FolderPermissionHandler`.
5. **Defence in depth:** every use case also declares who may run it (`[RequiresRole]` / `[RequiresAuthentication]`),
   enforced by a decorator around every handler (ADR-006), and the API is default-deny (a fallback authorization policy
   requires a signed-in user unless an endpoint opts out).
6. Grants are **replaced as a set** (`PUT /api/folders/{id}/permissions`). A missing list is a 400, never "remove everyone";
   an explicit empty list removes everyone. Users are validated through the Identity module's `IUserDirectory`, and the
   Folders tables have no foreign key to Identity tables (modules do not join each other's tables).

## Consequences

- Access changes apply on the next request without logging in again (grants are read per request).
- The AI pipeline (M3) must build `allowedFolderIds` from the same function, so chat can never see more than the folder
  endpoints show.
- **A leftover Write grant survives a demotion and revives on a later promotion.** A Manager with Write who is demoted to
  Viewer cannot write (the rule is evaluated per request), but the row stays; promoting the user back to Manager makes the
  Write effective again without a new grant. It is not cleaned up automatically because the Identity module must not reach
  into the Folders tables (module boundary) and the effect is visible and Admin-only: the permission list shows every
  grant. Mitigation: review the grants when promoting someone (the M4 admin page shows role and grants together). A
  cross-module cleanup through a `Contracts.Folders` port is the fix if this ever matters.

## Alternatives considered

- **Admin needs explicit grants:** closer to least privilege on paper, but an Admin controls the grants, so it adds
  friction without a security gain.
- **Role-independent grants (a Viewer with Write can write):** simpler, but contradicts "a Viewer gets 403 on upload".
- **403 for unreadable folders:** conventional, but lets any user enumerate folder ids.
