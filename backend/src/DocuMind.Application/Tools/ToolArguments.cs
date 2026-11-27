using System.Globalization;
using System.Text.Json;

namespace DocuMind.Application.Tools;

/// <summary>
/// Reads the <c>arguments</c> object of a tool call strictly: only the named fields, each at most once, each of the right JSON type. Anything
/// else (an unknown or repeated field, a field of the wrong type, a value that is not an object) makes the whole thing invalid. A malformed
/// id or date is NOT "fixed": it is refused. What a field's value may be (lengths, ranges) is the job of the tool's validator.
/// </summary>
internal sealed class ToolArgumentReader
{
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    public ToolArgumentReader(JsonElement? arguments, params string[] allowed)
    {
        if (arguments is null or { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null })
        {
            return; // no arguments at all
        }

        if (arguments.Value.ValueKind != JsonValueKind.Object)
        {
            IsValid = false;
            return;
        }

        foreach (var property in arguments.Value.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !_values.TryAdd(property.Name, property.Value))
            {
                IsValid = false; // a field the tool does not have, or the same field twice
            }
        }
    }

    public bool IsValid { get; private set; } = true;

    /// <summary>The string, or null when the field is absent, JSON null or empty. Any other JSON type makes the arguments invalid.</summary>
    public string? Text(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            IsValid = false;
            return null;
        }

        // An empty string means "not given" (the AI service's tool schema has no null, so an unused field may arrive empty). A required field
        // that is empty still fails its validator, so nothing becomes valid by being empty.
        return value.GetString() is { Length: > 0 } text ? text : null;
    }

    public Guid? Id(string name)
    {
        var text = Text(name);
        if (text is null)
        {
            return null;
        }

        if (!Guid.TryParseExact(text, "D", out var id))
        {
            IsValid = false;
            return null;
        }

        return id;
    }

    public DateTimeOffset? Date(string name)
    {
        var text = Text(name);
        if (text is null)
        {
            return null;
        }

        if (!DateTimeOffset.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            IsValid = false;
            return null;
        }

        return date;
    }
}
