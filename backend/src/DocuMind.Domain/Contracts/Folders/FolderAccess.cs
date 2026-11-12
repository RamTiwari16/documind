namespace DocuMind.Domain.Contracts.Folders;

/// <summary>What one caller may do in one folder. Other modules (Documents) receive it through the Folders contract.</summary>
public readonly record struct FolderAccess(bool CanRead, bool CanWrite)
{
    public static readonly FolderAccess None = new(false, false);
}
