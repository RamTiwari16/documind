using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Domain.Folders;

public readonly record struct FolderAccess(bool CanRead, bool CanWrite)
{
    public static readonly FolderAccess None = new(false, false);
}

/// <summary>
/// The single place that decides who may do what in a folder (ADR-003). Pure, so it is exhaustively unit-tested.
/// Deny by default: no grant, an undefined role or an undefined level all mean no access.
/// </summary>
public static class FolderAccessPolicy
{
    /// <param name="role">The caller's current role.</param>
    /// <param name="grant">The caller's explicit grant on the folder, or null when there is none.</param>
    public static FolderAccess Evaluate(Role role, FolderAccessLevel? grant) => role switch
    {
        Role.Admin => new FolderAccess(CanRead: true, CanWrite: true),
        Role.Manager => grant switch
        {
            FolderAccessLevel.Write => new FolderAccess(CanRead: true, CanWrite: true),
            FolderAccessLevel.Read => new FolderAccess(CanRead: true, CanWrite: false),
            _ => FolderAccess.None,
        },
        Role.Viewer => grant is FolderAccessLevel.Read or FolderAccessLevel.Write
            ? new FolderAccess(CanRead: true, CanWrite: false)
            : FolderAccess.None,
        _ => FolderAccess.None,
    };

    /// <summary>Whether a grant of this level makes sense for this role (a Viewer can never write).</summary>
    public static bool CanBeGranted(Role role, FolderAccessLevel level) => level switch
    {
        FolderAccessLevel.Read => true,
        FolderAccessLevel.Write => role is Role.Manager or Role.Admin,
        _ => false,
    };
}
