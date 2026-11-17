using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Folders;
using DocuMind.Domain.Folders;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace DocuMind.Api.Folders;

public sealed record CreateFolderRequest(string? Name, string? Description);

public sealed record GrantDto(Guid UserId, FolderAccessLevel Access);

/// <summary>The full grant set for the folder. A missing "grants" is rejected, so it can never be mistaken for "remove everyone".</summary>
public sealed record SetPermissionsRequest(IReadOnlyList<GrantDto>? Grants);

[Route("api/folders")]
public sealed class FoldersController : ApiControllerBase
{
    [HttpGet(Name = "ListMyFolders")]
    [ProducesResponseType<IReadOnlyList<FolderSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListMineAsync(
        [FromServices] IQueryHandler<ListMyFoldersQuery, IReadOnlyList<FolderSummary>> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ListMyFoldersQuery(), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpGet("{id:guid}", Name = "GetFolder")]
    [ProducesResponseType<FolderDetail>(StatusCodes.Status200OK)]
    [RequireFolderAccess(Policies.CanReadFolder)]
    public async Task<IActionResult> GetAsync(
        Guid id, [FromServices] IQueryHandler<GetFolderQuery, FolderDetail> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetFolderQuery(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpPost(Name = "CreateFolder")]
    [ProducesResponseType<FolderSummary>(StatusCodes.Status201Created)]
    [Authorize(Policies.RequireAdmin)]
    public async Task<IActionResult> CreateAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateFolderRequest? body,
        [FromServices] ICommandHandler<CreateFolderCommand, FolderSummary> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new CreateFolderCommand(body?.Name ?? string.Empty, body?.Description), cancellationToken);
        return result.IsFailure
            ? ProblemFor(result.Error)
            : Created($"/api/folders/{result.Value.Id}", result.Value);
    }

    [HttpGet("{id:guid}/permissions", Name = "GetFolderPermissions")]
    [ProducesResponseType<IReadOnlyList<FolderGrantEntry>>(StatusCodes.Status200OK)]
    [Authorize(Policies.RequireAdmin)]
    public async Task<IActionResult> GetPermissionsAsync(
        Guid id,
        [FromServices] IQueryHandler<GetFolderPermissionsQuery, IReadOnlyList<FolderGrantEntry>> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetFolderPermissionsQuery(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpPut("{id:guid}/permissions", Name = "SetFolderPermissions")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [Authorize(Policies.RequireAdmin)]
    public async Task<IActionResult> SetPermissionsAsync(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] SetPermissionsRequest? body,
        [FromServices] ICommandHandler<SetFolderPermissionsCommand> handler,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<GrantRequest> grants = body?.Grants?.Select(g => new GrantRequest(g.UserId, g.Access)).ToList() ?? null!;

        var result = await handler.Handle(new SetFolderPermissionsCommand(id, grants), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : NoContent();
    }
}
