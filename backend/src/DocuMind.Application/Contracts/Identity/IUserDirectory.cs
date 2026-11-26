using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Contracts.Identity;

/// <summary>What other modules (Folders, later Chat) may ask the Identity module about users.</summary>
public interface IUserDirectory
{
    /// <summary>Returns the users that exist among <paramref name="ids"/>; unknown ids are simply absent.</summary>
    Task<IReadOnlyList<UserSummary>> FindByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>What the prompt may say about a user (spec 6.4). Null when the user does not exist.</summary>
    Task<UserContext?> GetContextAsync(Guid id, CancellationToken cancellationToken);
}

public sealed record UserSummary(Guid Id, string Email, string DisplayName, Role Role);

/// <summary>
/// The personal context of a user that goes into the prompt: name, department and answer language. Deliberately without the
/// email, the security stamp or anything else that is not needed to address the user (spec 6.4: never secrets or tokens).
/// </summary>
public sealed record UserContext(Guid Id, string DisplayName, string Department, string Language);

/// <summary>A user who exists and is not locked out, with the role they have RIGHT NOW (read from the database, never from a token).</summary>
public sealed record ActiveUser(Guid Id, Role Role);

/// <summary>
/// The per-call check of the tool endpoint (M6): does this user still exist, are they not locked out, and what is their role now. A role
/// change or a lock-out therefore takes effect on the very next tool call, not when a token runs out.
/// </summary>
public interface IActiveUsers
{
    /// <summary>Null when the user does not exist, is locked out, or has no valid role.</summary>
    Task<ActiveUser?> FindAsync(Guid userId, CancellationToken cancellationToken);
}
