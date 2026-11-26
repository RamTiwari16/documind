using System.Globalization;
using System.Text.Json;
using DocuMind.Domain.Contracts.Tools;

namespace DocuMind.Domain.Tools;

/// <summary>
/// What the audit row of a tool call records about its arguments (ADR-012, ADR-018): their SHAPE, never the text that was typed. An id is
/// kept (it is an id), a date is kept (it is a date), a string is recorded as its length. Only the fields a tool really has are looked at,
/// by name, so neither a made-up field name nor its value can carry text into the row.
/// </summary>
public static class ToolCallAudit
{
    /// <summary>The audit column is nvarchar(1000); a value that would not fit is never cut (it would stop being JSON).</summary>
    public const int MaxJsonLength = 1000;

    public const string OutcomeOk = "ok";
    public const string OutcomeDenied = "denied";
    public const string OutcomeError = "error";

    private static readonly Dictionary<string, (string Name, Kind Kind)[]> Fields = new(StringComparer.Ordinal)
    {
        [ToolNames.ListMyFolders] = [],
        [ToolNames.SearchFiles] = [("nameQuery", Kind.Text), ("folderId", Kind.Id)],
        [ToolNames.GetDocumentInfo] = [("documentId", Kind.Id)],
        [ToolNames.SummarizeDocument] = [("documentId", Kind.Id)],
        [ToolNames.GetAuditStats] = [("from", Kind.Date), ("to", Kind.Date)],
    };

    private enum Kind
    {
        Text,
        Id,
        Date,
    }

    /// <summary>A JSON object such as <c>{"nameQuery":12,"folderId":"…"}</c>. Arguments that are not an object, or a tool that is not known, give <c>{}</c>.</summary>
    public static string ShapeOf(string tool, JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } given || !Fields.TryGetValue(tool, out var known))
        {
            return "{}";
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, kind) in known)
            {
                if (!given.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    writer.WriteString(name, value.ValueKind.ToString().ToLowerInvariant()); // a kind of JSON value, never its content
                    continue;
                }

                var text = value.GetString() ?? string.Empty;
                if (kind == Kind.Id && Guid.TryParse(text, out var id))
                {
                    writer.WriteString(name, id.ToString());
                }
                else if (kind == Kind.Date && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                {
                    writer.WriteString(name, date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                }
                else
                {
                    writer.WriteNumber(name, text.Length);
                }
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The column value of one call: <c>[{"tool","outcome","ms","args"}]</c>, never longer than <see cref="MaxJsonLength"/> (the arguments are dropped first).</summary>
    public static string CallJson(string tool, string outcome, long milliseconds, string shape)
    {
        var json = Build(tool, outcome, milliseconds, shape);
        return json.Length <= MaxJsonLength ? json : Build(tool, outcome, milliseconds, "{}");
    }

    private static string Build(string tool, string outcome, long milliseconds, string shape)
    {
        using var args = JsonDocument.Parse(shape);
        return "[" + JsonSerializer.Serialize(new { tool, outcome, ms = Math.Max(0, milliseconds), args = args.RootElement }) + "]";
    }
}
