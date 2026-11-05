using DocuMind.Application.Abstractions;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Identity;

/// <summary>A user as the Identity module knows it. <see cref="SecurityStamp"/> never leaves the server.</summary>
public sealed record UserAccount(
    Guid Id,
    string Email,
    string DisplayName,
    Role Role,
    string Department,
    string Language,
    string SecurityStamp,
    bool IsLockedOut)
{
    public UserProfile ToProfile() => new(Id, Email, DisplayName, Role, Department, Language);
}

/// <summary>The part of a user that API responses may show.</summary>
public sealed record UserProfile(Guid Id, string Email, string DisplayName, Role Role, string Department, string Language);

public sealed record NewUser(string Email, string DisplayName, string Password, Role Role, string Department, string Language);

public enum CredentialStatus
{
    Succeeded,
    InvalidCredentials,
    LockedOut,

    /// <summary>Refused unchecked because too many attempts were queued for this account. The client still sees the generic 401.</summary>
    Busy,
}

/// <param name="Account">The user when the email is known (also on failure, for the audit trail); null otherwise.</param>
/// <param name="LockoutStarted">True only on the attempt that tipped the account into lock-out.</param>
public sealed record CredentialCheck(CredentialStatus Status, UserAccount? Account, bool LockoutStarted = false);

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

/// <summary>Everything a successful login or refresh hands back. The refresh token value is for the cookie only.</summary>
public sealed record AuthTokens(
    AccessToken AccessToken,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    UserProfile User);

/// <summary>Passwords, lock-out and roles live in ASP.NET Core Identity; Application only sees this port.</summary>
public interface IUserAccountService
{
    /// <summary>Verifies the password, counts failures and applies lock-out. Must take similar time for unknown emails.</summary>
    Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken);

    Task<UserAccount?> FindByIdAsync(Guid id, CancellationToken cancellationToken);

    Task<PagedResult<UserAccount>> ListAsync(int page, int pageSize, CancellationToken cancellationToken);

    Task<Result<UserAccount>> CreateAsync(NewUser user, CancellationToken cancellationToken);

    /// <summary>Changes the role and rotates the security stamp, which ends the user's access tokens at once.</summary>
    Task<Result> ChangeRoleAsync(Guid id, Role role, CancellationToken cancellationToken);

    Task<int> CountInRoleAsync(Role role, CancellationToken cancellationToken);
}

public interface IAccessTokenService
{
    AccessToken Issue(UserAccount account);
}

public interface IAuthSettings
{
    TimeSpan RefreshTokenLifetime { get; }

    /// <summary>Absolute limit for one login, however often it is refreshed.</summary>
    TimeSpan MaxSessionLifetime { get; }
}

/// <summary>Called for every authenticated request: is this token's security stamp still the user's current one?</summary>
public interface ISessionValidator
{
    Task<bool> IsCurrentAsync(Guid userId, string securityStamp, CancellationToken cancellationToken);
}

public static class IdentityErrors
{
    public static readonly Error InvalidCredentials =
        Error.Unauthorized("Auth.InvalidCredentials", "The email or password is incorrect.");

    public static readonly Error InvalidRefreshToken =
        Error.Unauthorized("Auth.InvalidRefreshToken", "The session is not valid. Please sign in again.");

    /// <summary>Two refreshes of one token raced and this one lost. The cookie must NOT be cleared: the winner's new cookie is the live one.</summary>
    public static readonly Error RefreshConflict =
        Error.Conflict("Auth.RefreshConflict", "The session was refreshed by another request. Please retry.");

    public static readonly Error UserNotFound =
        Error.NotFound("User.NotFound", "The user was not found.");

    public static readonly Error LastAdmin =
        Error.Conflict("User.LastAdmin", "The last administrator cannot be demoted.");

    public static readonly Error EmailTaken =
        Error.Conflict("User.EmailTaken", "A user with this email already exists.");
}
