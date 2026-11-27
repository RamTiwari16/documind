using System.Text.RegularExpressions;

namespace DocuMind.Domain.Contracts.Tools;

/// <summary>
/// The one place that knows the <c>Details</c> text of a tool-call audit row: <c>tool=&lt;name&gt;</c>, or <c>tool=&lt;name&gt;;error=&lt;code&gt;</c>.
/// The tool endpoint writes it and the audit statistics read it back, so the two cannot drift apart. The name is a catalog name or
/// <see cref="UnknownTool"/>, and the error is one of a fixed set of codes: never typed text.
/// </summary>
public static partial class ToolCallDetails
{
    /// <summary>What a name that is not in the catalog is recorded as: the typed name is never stored.</summary>
    public const string UnknownTool = "unknown";

    [GeneratedRegex(@"\Atool=(?<name>[a-z_]{1,40})(;error=[a-z_]{1,40})?\z")]
    private static partial Regex Pattern();

    public static string Format(string tool, string? errorCode = null) =>
        errorCode is null ? $"tool={tool}" : $"tool={tool};error={errorCode}";

    /// <summary>The tool name of a details text, or null when the text is not in this format.</summary>
    public static string? ToolOf(string? details) =>
        details is not null && Pattern().Match(details) is { Success: true } match ? match.Groups["name"].Value : null;
}
