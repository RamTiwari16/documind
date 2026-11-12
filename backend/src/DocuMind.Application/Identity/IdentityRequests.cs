using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Identity;

// Anonymous on purpose: these are how a caller becomes authenticated.
public sealed record LoginCommand(string Email, string Password);

public sealed record RefreshCommand(string? RefreshToken);

public sealed record LogoutCommand(string? RefreshToken);

[RequiresAuthentication]
public sealed record GetCurrentUserQuery;

[RequiresRole(Role.Admin)]
public sealed record ListUsersQuery(int Page = 1, int PageSize = Paging.DefaultPageSize);

[RequiresRole(Role.Admin)]
public sealed record CreateUserCommand(
    string Email,
    string DisplayName,
    string Password,
    Role Role,
    string Department,
    string Language);

[RequiresRole(Role.Admin)]
public sealed record ChangeUserRoleCommand(Guid UserId, Role Role);
