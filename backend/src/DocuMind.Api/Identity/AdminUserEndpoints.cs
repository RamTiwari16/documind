using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.Identity;

public sealed record CreateUserRequest(string? Email, string? DisplayName, string? Password, Role? Role, string? Department, string? Language);

public sealed record ChangeRoleRequest(Role? Role);

internal sealed class AdminUserEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        // Admin only at the endpoint AND again inside every use case ([RequiresRole]); either one alone would be enough.
        var users = app.MapGroup("/api/admin/users").RequireAuthorization(Policies.RequireAdmin);

        users.MapGet("/", ListAsync).WithName("ListUsers");
        users.MapPost("/", CreateAsync).WithName("CreateUser");
        users.MapPut("/{id:guid}/role", ChangeRoleAsync).WithName("ChangeUserRole");
    }

    private static async Task<IResult> ListAsync(
        IQueryHandler<ListUsersQuery, PagedResult<UserProfile>> handler,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListUsersQuery(page, pageSize), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static async Task<IResult> CreateAsync(
        CreateUserRequest? body,
        ICommandHandler<CreateUserCommand, UserProfile> handler,
        CancellationToken cancellationToken)
    {
        var command = new CreateUserCommand(
            body?.Email ?? string.Empty,
            body?.DisplayName ?? string.Empty,
            body?.Password ?? string.Empty,
            body?.Role ?? default,
            body?.Department ?? string.Empty,
            body?.Language ?? "en");

        var result = await handler.Handle(command, cancellationToken);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/api/admin/users/{result.Value.Id}", result.Value);
    }

    private static async Task<IResult> ChangeRoleAsync(
        Guid id,
        ChangeRoleRequest? body,
        ICommandHandler<ChangeUserRoleCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ChangeUserRoleCommand(id, body?.Role ?? default), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
    }
}
