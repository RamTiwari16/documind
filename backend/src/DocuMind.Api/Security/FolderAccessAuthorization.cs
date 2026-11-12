using System.Security.Claims;
using DocuMind.Api.Http;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using Microsoft.AspNetCore.Authorization;

namespace DocuMind.Api.Security;

/// <summary>
/// The resource-based authorization handler (spec component 14): decides CanReadFolder / CanWriteFolder for one folder id.
/// The decision itself is <see cref="FolderAccessPolicy"/>; this only gathers the caller, the grant and the folder.
/// It lives in Security, not in a module, because the Folders and the Documents endpoints both use it.
/// </summary>
internal sealed class FolderPermissionHandler(IFolderAccessService access, IHttpContextAccessor httpContext)
    : AuthorizationHandler<FolderAccessRequirement, Guid>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, FolderAccessRequirement requirement, Guid folderId)
    {
        if (!Guid.TryParse(context.User.FindFirstValue("sub"), out var userId) ||
            !RoleNames.TryParse(context.User.FindFirstValue("role"), out var role))
        {
            return; // no requirement succeeded: the user is denied
        }

        var cancellationToken = httpContext.HttpContext?.RequestAborted ?? CancellationToken.None;
        var result = await access.GetAccessAsync(userId, role, folderId, cancellationToken);

        var allowed = result.Exists && requirement.Level switch
        {
            FolderAccessLevel.Read => result.Access.CanRead,
            FolderAccessLevel.Write => result.Access.CanWrite,
            _ => false,
        };

        if (allowed)
        {
            context.Succeed(requirement);
        }
    }
}

/// <summary>
/// Guards a folder-scoped endpoint. A folder the caller cannot read answers 404, exactly like one that does not exist, so
/// folder ids cannot be probed; a readable folder without write access answers 403 (ADR-003). Which folder is meant comes
/// from <paramref name="folderIdOf"/>: by default the {id} route value; a document route looks up the document's folder.
/// A route whose target cannot be resolved (a malformed id, an unknown document) answers the same 404.
/// </summary>
internal sealed class FolderAccessFilter(string policy, Func<HttpContext, ValueTask<Guid?>>? folderIdOf = null, Error? notFound = null)
    : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var folderId = folderIdOf is null ? RouteFolderId(http) : await folderIdOf(http);

        var missing = notFound ?? FolderAccessErrors.NotFound;
        var denied = folderId is { } id ? await DeniedAsync(http, id, policy, missing) : missing.ToProblem();
        return denied ?? await next(context);
    }

    /// <summary>Null when the caller may proceed, otherwise the ready-made 404 or 403.</summary>
    public static async Task<IResult?> DeniedAsync(HttpContext http, Guid folderId, string policy, Error notFound)
    {
        var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();

        if (!(await authorization.AuthorizeAsync(http.User, folderId, Policies.CanReadFolder)).Succeeded)
        {
            return notFound.ToProblem();
        }

        if (policy == Policies.CanWriteFolder &&
            !(await authorization.AuthorizeAsync(http.User, folderId, Policies.CanWriteFolder)).Succeeded)
        {
            return FolderAccessErrors.WriteForbidden.ToProblem();
        }

        return null;
    }

    private static Guid? RouteFolderId(HttpContext http) =>
        Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var folderId) ? folderId : null;
}

public static class FolderAccessEndpointExtensions
{
    /// <summary>Requires the folder policy for the {id} route value. Use CanReadFolder or CanWriteFolder.</summary>
    public static RouteHandlerBuilder RequireFolderAccess(this RouteHandlerBuilder builder, string policy) =>
        builder.AddEndpointFilter(new FolderAccessFilter(policy));

    /// <summary>The same rule for a route whose {id} is not a folder: <paramref name="folderIdOf"/> finds the folder.</summary>
    internal static RouteHandlerBuilder RequireFolderAccess(
        this RouteHandlerBuilder builder, string policy, Func<HttpContext, ValueTask<Guid?>> folderIdOf, Error notFound) =>
        builder.AddEndpointFilter(new FolderAccessFilter(policy, folderIdOf, notFound));
}
