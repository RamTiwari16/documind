using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Application.Folders;

public sealed record FolderSummary(Guid Id, string Name, string Description, bool CanWrite);

public sealed record FolderDetail(Guid Id, string Name, string Description, bool CanWrite, DateTimeOffset CreatedAt);

/// <summary>One row of a folder's permission list, with enough user data for an admin screen.</summary>
public sealed record FolderGrantEntry(Guid UserId, string Email, string DisplayName, Role Role, FolderAccessLevel Access);

public sealed record GrantRequest(Guid UserId, FolderAccessLevel Access);

[RequiresAuthentication]
public sealed record ListMyFoldersQuery;

[RequiresAuthentication]
public sealed record GetFolderQuery(Guid FolderId);

[RequiresRole(Role.Admin)]
public sealed record CreateFolderCommand(string Name, string? Description);

[RequiresRole(Role.Admin)]
public sealed record GetFolderPermissionsQuery(Guid FolderId);

/// <summary>Replaces the folder's whole grant set (not a patch): what is not listed loses access.</summary>
[RequiresRole(Role.Admin)]
public sealed record SetFolderPermissionsCommand(Guid FolderId, IReadOnlyList<GrantRequest> Grants);

public sealed record FolderAccessResult(bool Exists, FolderAccess Access);

/// <summary>Used by the resource-based authorization handler and by handlers that return folder data.</summary>
public interface IFolderAccessService
{
    Task<FolderAccessResult> GetAccessAsync(Guid userId, Role role, Guid folderId, CancellationToken cancellationToken);
}

public static class FolderErrors
{
    /// <summary>Returned both for a folder that does not exist and for one the caller may not read (no existence oracle).</summary>
    public static readonly Error NotFound = Error.NotFound("Folder.NotFound", "The folder was not found.");

    public static readonly Error NameTaken = Error.Conflict("Folder.NameTaken", "A folder with this name already exists.");

    public static Error UnknownUsers(IEnumerable<Guid> ids) =>
        Error.Validation("Folder.UnknownUser", $"These users do not exist: {string.Join(", ", ids)}.");

    public static Error WriteNotAllowed(IEnumerable<Guid> ids) =>
        Error.Validation(
            "Folder.WriteNotAllowedForRole",
            $"Write access can only be granted to Managers and Admins. Offending users: {string.Join(", ", ids)}.");
}
