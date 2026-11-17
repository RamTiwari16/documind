using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace DocuMind.Api.Identity;

public sealed record CreateUserRequest(string? Email, string? DisplayName, string? Password, Role? Role, string? Department, string? Language);

public sealed record ChangeRoleRequest(Role? Role);

/// <summary>Admin only at the controller AND again inside every use case ([RequiresRole]); either one alone would be enough.</summary>
[Route("api/admin/users")]
[Authorize(Policies.RequireAdmin)]
public sealed class AdminUsersController : ApiControllerBase
{
    [HttpGet(Name = "ListUsers")]
    [ProducesResponseType<PagedResult<UserProfile>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListAsync(
        [FromServices] IQueryHandler<ListUsersQuery, PagedResult<UserProfile>> handler,
        CancellationToken cancellationToken,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListUsersQuery(page, pageSize), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpPost(Name = "CreateUser")]
    [ProducesResponseType<UserProfile>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateUserRequest? body,
        [FromServices] ICommandHandler<CreateUserCommand, UserProfile> handler,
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
            ? ProblemFor(result.Error)
            : Created($"/api/admin/users/{result.Value.Id}", result.Value);
    }

    [HttpPut("{id:guid}/role", Name = "ChangeUserRole")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ChangeRoleAsync(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ChangeRoleRequest? body,
        [FromServices] ICommandHandler<ChangeUserRoleCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ChangeUserRoleCommand(id, body?.Role ?? default), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : NoContent();
    }
}
