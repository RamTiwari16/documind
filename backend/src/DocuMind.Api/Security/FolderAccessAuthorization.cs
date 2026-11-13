using System.Security.Claims;
using DocuMind.Api.Http;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;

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
/// Guards a folder-scoped action. A folder the caller cannot read answers 404, exactly like one that does not exist, so
/// folder ids cannot be probed; a readable folder without write access answers 403 (ADR-003). Which folder is meant comes
/// from <see cref="FolderIdAsync"/>: the {id} route value here, the document's folder in the Documents module. A route whose
/// target cannot be resolved (a malformed id, an unknown document) answers the same 404.
/// It is a resource filter, so it runs before model binding: a caller who may not touch the folder never has a body parsed.
/// </summary>
public abstract class FolderAccessFilterAttribute(string policy) : Attribute, IAsyncResourceFilter
{
    /// <summary>The folder whose rules apply to this request; null when the route does not name one (a 404).</summary>
    protected abstract ValueTask<Guid?> FolderIdAsync(HttpContext http);

    /// <summary>What a caller is told when the folder is missing or hidden from them.</summary>
    protected abstract Error NotFound { get; }

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var folderId = await FolderIdAsync(http);

        var denied = folderId is { } id ? await DeniedAsync(http, id, policy, NotFound) : NotFound.ToProblem();
        if (denied is not null)
        {
            context.Result = denied.AsActionResult();
            return;
        }

        await next();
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
}

/// <summary>Requires the folder policy (<see cref="Policies.CanReadFolder"/> or <see cref="Policies.CanWriteFolder"/>) for the {id} route value.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireFolderAccessAttribute(string policy) : FolderAccessFilterAttribute(policy)
{
    protected override Error NotFound => FolderAccessErrors.NotFound;

    protected override ValueTask<Guid?> FolderIdAsync(HttpContext http) =>
        ValueTask.FromResult(Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var folderId) ? (Guid?)folderId : null);
}
