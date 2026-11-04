namespace DocuMind.Domain.Folders;

/// <summary>An explicit grant of one user on one folder. Unique per (folder, user).</summary>
public sealed class FolderGrant
{
    private FolderGrant()
    {
    }

    public Guid FolderId { get; private set; }

    public Guid UserId { get; private set; }

    public FolderAccessLevel Access { get; private set; }

    public static FolderGrant Grant(Guid folderId, Guid userId, FolderAccessLevel access)
    {
        if (!Enum.IsDefined(access))
        {
            throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown access level.");
        }

        return new FolderGrant { FolderId = folderId, UserId = userId, Access = access };
    }

    public void ChangeAccess(FolderAccessLevel access)
    {
        if (!Enum.IsDefined(access))
        {
            throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown access level.");
        }

        Access = access;
    }
}
