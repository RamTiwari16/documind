using System.Security.Claims;
using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using Microsoft.AspNetCore.Authorization;

namespace DocuMind.Api.Folders;

/// <summary>
/// The resource-based authorization handler (spec component 14): decides CanReadFolder / CanWriteFolder for one folder id.
/// The decision itself is <see cref="FolderAccessPolicy"/>; this only gathers the caller, the grant and the folder.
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
/// Guards a folder-scoped endpoint ({id} route value). A folder the caller cannot read answers 404, exactly like one that
/// does not exist, so folder ids cannot be probed; a readable folder without write access answers 403 (ADR-003).
/// </summary>
internal sealed class FolderAccessFilter(string policy) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var folderId))
        {
            return NotFound();
        }

        var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();

        if (!(await authorization.AuthorizeAsync(http.User, folderId, Policies.CanReadFolder)).Succeeded)
        {
            return NotFound();
        }

        if (policy == Policies.CanWriteFolder &&
            !(await authorization.AuthorizeAsync(http.User, folderId, Policies.CanWriteFolder)).Succeeded)
        {
            return ProblemMapping.Problem(
                StatusCodes.Status403Forbidden, "Forbidden", "Folder.WriteForbidden", "You have read-only access to this folder.");
        }

        return await next(context);
    }

    private static IResult NotFound() => FolderErrors.NotFound.ToProblem();
}

public static class FolderAccessEndpointExtensions
{
    /// <summary>Requires the folder policy for the {id} route value. Use CanReadFolder or CanWriteFolder.</summary>
    public static RouteHandlerBuilder RequireFolderAccess(this RouteHandlerBuilder builder, string policy) =>
        builder.AddEndpointFilter(new FolderAccessFilter(policy));
}
