using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Contracts.Folders;

public sealed record FolderAccessResult(bool Exists, FolderAccess Access);

/// <summary>
/// The only way another module asks "can this user do X in this folder" (ADR-003). Used by the resource-based authorization
/// handler and by every handler that touches data inside a folder, so a handler never trusts its caller.
/// </summary>
public interface IFolderAccessService
{
    Task<FolderAccessResult> GetAccessAsync(Guid userId, Role role, Guid folderId, CancellationToken cancellationToken);
}

/// <summary>A folder the user may read: its id and its name (the name is shown to the user in the folder list anyway).</summary>
public sealed record ReadableFolder(Guid Id, string Name);

/// <summary>
/// The folders a user may read, as ids: what the chat sends to the AI service as <c>allowedFolderIds</c> (spec 5.1 step 2). Built
/// from the same rule as every folder endpoint (ADR-003: Admin all, others the folders with a Read or Write grant, nobody an empty
/// list), so the chat can never see more than the folder endpoints show.
/// </summary>
public interface IReadableFolders
{
    /// <summary>Never null; empty when the user can read nothing. Ordered, so the same user gets the same list every time.</summary>
    Task<IReadOnlyList<Guid>> GetReadableFolderIdsAsync(Guid userId, Role role, CancellationToken cancellationToken);

    /// <summary>
    /// The same folders as <see cref="GetReadableFolderIdsAsync"/>, in the same order, with their names. The chat sends the names so the
    /// AI service can resolve "in the HR folder"; the ids stay the only authority and a name of a folder the user cannot read is never
    /// in this list.
    /// </summary>
    Task<IReadOnlyList<ReadableFolder>> GetReadableFoldersAsync(Guid userId, Role role, CancellationToken cancellationToken);
}

/// <summary>The answers every folder-scoped endpoint gives, in one place, so a document route and a folder route cannot drift apart.</summary>
public static class FolderAccessErrors
{
    /// <summary>For a folder that does not exist and for one the caller may not read alike (no existence oracle).</summary>
    public static readonly Error NotFound = Error.NotFound("Folder.NotFound", "The folder was not found.");

    /// <summary>The caller can read the folder but not write to it.</summary>
    public static readonly Error WriteForbidden = Error.Forbidden("Folder.WriteForbidden", "You have read-only access to this folder.");
}

/// <summary>A folder the user may read, and whether they may also write to it (<c>list_my_folders</c>).</summary>
public sealed record AccessibleFolder(Guid Id, string Name, bool CanWrite);

/// <summary>
/// The folders a user may read with their write flag, from the same rule as every folder endpoint (ADR-003: Admin all, others the folders
/// with a Read or Write grant, nobody an empty list). Other modules (Documents, Tools) read the user's folders only through this.
/// </summary>
public interface IFolderCatalog
{
    /// <summary>Never null; empty when the user can read nothing. Ordered by id, so the same user gets the same list every time.</summary>
    Task<IReadOnlyList<AccessibleFolder>> ListReadableAsync(Guid userId, Role role, CancellationToken cancellationToken);
}
