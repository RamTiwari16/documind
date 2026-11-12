using System.Text.Json;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.Documents;

/// <summary>Routing keys of the topic exchange <c>documind.events</c> (ADR-007). The Python worker uses the same names.</summary>
public static class IngestionRouting
{
    public const string Uploaded = "document.uploaded";
    public const string Deleted = "document.deleted";
    public const string Ingested = "document.ingested";
    public const string Failed = "document.failed";
}

/// <summary>API to worker: a stored file waits to be ingested (also sent again by "reprocess"). Spec 4.5, plus <c>fileName</c>.</summary>
public sealed record DocumentUploadedMessage(
    Guid DocumentId, Guid FolderId, string StoragePath, string ContentHash, string FileName, string? CorrelationId)
{
    public static DocumentUploadedMessage For(Document document, string? correlationId) =>
        new(document.Id, document.FolderId, document.StoragePath, document.ContentHash, document.FileName, correlationId);
}

/// <summary>API to worker: remove the document's chunks from the vector store.</summary>
public sealed record DocumentDeletedMessage(Guid DocumentId, string? CorrelationId);

/// <summary>Worker to API: the document's chunks are stored.</summary>
public sealed record DocumentIngestedMessage(Guid DocumentId, int ChunkCount, IReadOnlyList<string>? InjectionFlags);

/// <summary>Worker to API: the document could not be ingested. <c>Message</c> is a fixed sentence per code, never document text.</summary>
public sealed record DocumentFailedMessage(Guid DocumentId, string ErrorCode, string? Message);

/// <summary>Camel-case JSON, as the worker reads and writes it. Used for outbox payloads and for events coming back.</summary>
public static class IngestionJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Null when the body is not valid JSON of that shape (the caller dead-letters it).</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> body)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>correlationId</c> field of an outbox payload, or null when there is none.</summary>
    public static string? CorrelationIdOf(string payloadJson) => StringField(payloadJson, "correlationId");

    public static Guid? GuidField(string payloadJson, string name) =>
        Guid.TryParse(StringField(payloadJson, name), out var value) ? value : null;

    private static string? StringField(string json, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(name, out var property) &&
                   property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
