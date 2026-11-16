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
