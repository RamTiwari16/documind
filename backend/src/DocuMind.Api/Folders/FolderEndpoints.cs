using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Folders;
using DocuMind.Domain.Folders;

namespace DocuMind.Api.Folders;

public sealed record CreateFolderRequest(string? Name, string? Description);

public sealed record GrantDto(Guid UserId, FolderAccessLevel Access);

/// <summary>The full grant set for the folder. A missing "grants" is rejected, so it can never be mistaken for "remove everyone".</summary>
public sealed record SetPermissionsRequest(IReadOnlyList<GrantDto>? Grants);

internal sealed class FolderEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        var folders = app.MapGroup("/api/folders");

        folders.MapGet("/", ListMineAsync).WithName("ListMyFolders");

        folders.MapGet("/{id:guid}", GetAsync)
            .RequireFolderAccess(Policies.CanReadFolder)
            .WithName("GetFolder");

        folders.MapPost("/", CreateAsync)
            .RequireAuthorization(Policies.RequireAdmin)
            .WithName("CreateFolder");

        folders.MapGet("/{id:guid}/permissions", GetPermissionsAsync)
            .RequireAuthorization(Policies.RequireAdmin)
            .WithName("GetFolderPermissions");

        folders.MapPut("/{id:guid}/permissions", SetPermissionsAsync)
            .RequireAuthorization(Policies.RequireAdmin)
            .WithName("SetFolderPermissions");
    }

    private static async Task<IResult> ListMineAsync(
        IQueryHandler<ListMyFoldersQuery, IReadOnlyList<FolderSummary>> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ListMyFoldersQuery(), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static async Task<IResult> GetAsync(
        Guid id, IQueryHandler<GetFolderQuery, FolderDetail> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetFolderQuery(id), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static async Task<IResult> CreateAsync(
        CreateFolderRequest? body, ICommandHandler<CreateFolderCommand, FolderSummary> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new CreateFolderCommand(body?.Name ?? string.Empty, body?.Description), cancellationToken);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/api/folders/{result.Value.Id}", result.Value);
    }

    private static async Task<IResult> GetPermissionsAsync(
        Guid id, IQueryHandler<GetFolderPermissionsQuery, IReadOnlyList<FolderGrantEntry>> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetFolderPermissionsQuery(id), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static async Task<IResult> SetPermissionsAsync(
        Guid id, SetPermissionsRequest? body, ICommandHandler<SetFolderPermissionsCommand> handler, CancellationToken cancellationToken)
    {
        IReadOnlyList<GrantRequest> grants = body?.Grants?.Select(g => new GrantRequest(g.UserId, g.Access)).ToList() ?? null!;

        var result = await handler.Handle(new SetFolderPermissionsCommand(id, grants), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
    }
}
