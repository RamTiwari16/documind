using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Domain.Contracts.Tools;

/// <summary>The names of the five tools the assistant may use (spec 5.2). All of them only READ: there is no write tool, and there is never one.</summary>
public static class ToolNames
{
    public const string ListMyFolders = "list_my_folders";
    public const string SearchFiles = "search_files";
    public const string GetDocumentInfo = "get_document_info";
    public const string SummarizeDocument = "summarize_document";
    public const string GetAuditStats = "get_audit_stats";
}

/// <summary>
/// Who may use which tool: the one table both sides read. The chat puts <see cref="AllowedFor"/> into <c>allowedTools</c> (the AI service
/// offers nothing else), and the tool endpoint asks <see cref="IsAllowed"/> again on every call with the role the DATABASE says the caller
/// has right now. Unknown names and undefined roles are allowed nothing.
/// </summary>
public static class ToolCatalog
{
    private static readonly string[] Everyone =
        [ToolNames.ListMyFolders, ToolNames.SearchFiles, ToolNames.GetDocumentInfo, ToolNames.SummarizeDocument];

    private static readonly string[] AdminsOnly = [ToolNames.GetAuditStats];

    public static IReadOnlyList<string> All { get; } = [.. Everyone, .. AdminsOnly];

    public static bool IsKnown(string? name) => name is not null && All.Contains(name, StringComparer.Ordinal);

    public static IReadOnlyList<string> AllowedFor(Role role) => role switch
    {
        Role.Admin => All,
        Role.Manager or Role.Viewer => Everyone,
        _ => [],
    };

    public static bool IsAllowed(Role role, string? name) => name is not null && AllowedFor(role).Contains(name, StringComparer.Ordinal);
}

/// <summary>The caps of the tools (M6 plan): every list is short and every string is cut, so a tool result is small whatever the data.</summary>
public static class ToolLimits
{
    public const int MaxFolders = 50;
    public const int MaxSearchResults = 10;
    public const int MaxTopFlags = 10;

    /// <summary>The longest file or folder name a tool result carries (a document name can have 255 characters).</summary>
    public const int MaxResultString = 200;

    public const int MaxNameQuery = 100;

    /// <summary>The largest body the tool endpoint reads.</summary>
    public const int MaxArgumentBytes = 4096;

    public const int MaxAuditRangeDays = 90;
    public const int DefaultAuditRangeDays = 7;

    /// <summary>The context token lives at most this long (spec 5.2: two minutes).</summary>
    public const int MaxContextTokenSeconds = 120;
}
