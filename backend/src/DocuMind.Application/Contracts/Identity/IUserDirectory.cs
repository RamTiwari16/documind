using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Contracts.Identity;

/// <summary>What other modules (Folders, later Chat) may ask the Identity module about users.</summary>
public interface IUserDirectory
{
    /// <summary>Returns the users that exist among <paramref name="ids"/>; unknown ids are simply absent.</summary>
    Task<IReadOnlyList<UserSummary>> FindByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

public sealed record UserSummary(Guid Id, string Email, string DisplayName, Role Role);
