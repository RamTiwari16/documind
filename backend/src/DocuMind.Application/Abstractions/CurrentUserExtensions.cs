using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Abstractions;

public static class CurrentUserExtensions
{
    /// <summary>True only when the caller is signed in AND has both an id and a role (never partially).</summary>
    public static bool TryGetActor(this ICurrentUser user, out Guid id, out Role role)
    {
        if (user is { IsAuthenticated: true, UserId: { } userId, Role: { } userRole })
        {
            id = userId;
            role = userRole;
            return true;
        }

        id = Guid.Empty;
        role = default;
        return false;
    }
}
