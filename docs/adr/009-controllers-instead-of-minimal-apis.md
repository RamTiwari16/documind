# ADR-009: MVC controllers instead of Minimal APIs for the HTTP layer

- Status: Accepted
- Date: 2026-11-13
- Milestone: between M2 and M3 (refactor, no behaviour change)

## Context

M0 to M2 built the 18 endpoints as Minimal APIs: one `*Endpoints` class per module, mapped through an `IEndpointModule` list, with
custom `IEndpointFilter`s for folder access, the upload limits and the same-origin check. The project owner prefers controllers
(the more widely known style, one class per resource, attributes on the action). The handlers, validators, `Result` type and
permission rules are unaffected: the Api layer is only an adapter.

## Decision

1. **One controller per module** under `DocuMind.Api/<Module>/`: `AuthController`, `AdminUsersController`, `FoldersController`,
   `DocumentsController`, `AuditController`. All derive from `ApiControllerBase` (`[ApiController]`). A controller action turns the
   request into one command or query, calls the handler and returns `ProblemFor(error)` or the success result. No rule lives in the body.
2. **Same URLs, same bodies, same status codes.** Errors still go through `ProblemMapping`; MVC actions return the same
   `ProblemDetails` documents because a small adapter (`AsActionResult`) runs the existing `IResult` problems. The automatic
   model-state 400 of `[ApiController]` is replaced (`InvalidModelStateResponseFactory`) by one `Request.Malformed` ProblemDetails with
   no framework text, and MVC's implicit `[Required]` on non-nullable reference types is switched off: the use-case validators
   decide what is required.
3. **Who may call an action is declared with attributes**: `[Authorize(Policies.RequireAdmin)]`, `[AllowAnonymous]` (login, refresh,
   logout only), `[EnableRateLimiting(...)]`. The fallback authorization policy is unchanged, so an action with no attribute is still
   closed to anonymous callers. `AccessMatrixTests` is unchanged and still the check.
4. **Endpoint filters became MVC resource filters**, because a resource filter also runs before model binding: a caller who may not
   touch a folder, or who is over the upload limit, never has a body parsed. `RequireFolderAccess` (folder in `{id}`) and
   `RequireDocumentFolderAccess` (document in `{id}`, the folder looked up) are attributes over one base class,
   `UploadRateLimitFilter` is applied with `[ServiceFilter(Order = -1)]` so it runs before the folder check (a database read), and
   `SameOriginFilter` guards refresh and logout.
5. **The upload body limit stays configuration.** `[RequestSizeLimit]` takes a constant, but the cap is `Documents:MaxUploadBytes`. The
   `[UploadSizeLimit]` marker is turned into request-size endpoint metadata by `UploadSizeLimitConvention` at start-up, and
   `RequestBodyLimitMiddleware` honours it exactly as before.
6. **JSON options are set twice.** MVC keeps its own `JsonOptions`, separate from `ConfigureHttpJsonOptions`, so the
   `StrictEnumConverter` is added to both. Without it MVC would accept `"role": 3` or `"Viewer, Manager"` again (that is the bug the
   converter exists for).
7. **Test-only endpoints are probe controllers.** `IEndpointModule` is gone. A test factory adds a probe with
   `AddProbeController<T>()`, which registers exactly that type as an application part for that factory's host only.

## Consequences

- The Api layer is MVC (`AddControllers`, `MapControllers`); `/health` stays a mapped health check.
- A new endpoint is a controller action with an authorization attribute and a row in `AccessMatrixTests`. Controllers must be public
  and are discovered by convention, so a new one needs no registration.
- Resource filters run for the whole request including writing the response, so the upload concurrency lease is held exactly as long as
  with the endpoint filter.
- The extra MVC services (formatters, model binding, API behaviour) add a little start-up cost and memory. Not measured; the API is not
  on a latency-critical path.

## Alternatives considered

- **Keep Minimal APIs.** Fewer moving parts and slightly faster; rejected only because the owner prefers controllers.
- **Controllers plus a service layer between controller and handler.** The handlers already are the use-case layer; another one would
  only forward calls.
- **`[RequestSizeLimit(long)]` with a constant.** Cannot follow the configured upload cap.
- **MVC action filters instead of resource filters.** Run after model binding, so a body would be parsed before access is checked.
