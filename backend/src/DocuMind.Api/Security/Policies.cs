using DocuMind.Domain.Folders;
using Microsoft.AspNetCore.Authorization;

namespace DocuMind.Api.Security;

public static class Policies
{
    public const string RequireAdmin = "RequireAdmin";
    public const string CanReadFolder = "CanReadFolder";
    public const string CanWriteFolder = "CanWriteFolder";
}

/// <summary>What a folder-scoped policy asks for. The resource passed to the authorization service is the folder id.</summary>
public sealed class FolderAccessRequirement(FolderAccessLevel level) : IAuthorizationRequirement
{
    public FolderAccessLevel Level { get; } = level;
}
