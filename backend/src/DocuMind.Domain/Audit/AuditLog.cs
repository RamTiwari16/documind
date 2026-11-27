using DocuMind.Domain.Contracts.Audit;

namespace DocuMind.Domain.Audit;

/// <summary>One immutable audit row. Callers must pass already-masked text: this type never sees raw personal data.</summary>
public sealed class AuditLog
{
    public const int MaxActionLength = 100;
    public const int MaxResourceTypeLength = 50;
    public const int MaxResourceIdLength = 64;
    public const int MaxCorrelationIdLength = 64;
    public const int MaxDetailsLength = 2000;
    public const int MaxIntentLength = 50;
    public const int MaxModelLength = 100;
    public const int MaxTemplateVersionLength = 100;
    public const int MaxGuardrailFlagsLength = 500;
    public const int MaxToolCallsJsonLength = 1000;

    private AuditLog()
    {
    }

    public Guid Id { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    public Guid? UserId { get; private set; }

    public string Action { get; private set; } = string.Empty;

    public AuditOutcome Outcome { get; private set; }

    public string? ResourceType { get; private set; }

    public string? ResourceId { get; private set; }

    public string? CorrelationId { get; private set; }

    public string? Details { get; private set; }

    // The columns below are filled by AI turns and tool calls only (spec 4.6).
    public string? Intent { get; private set; }

    public string? Model { get; private set; }

    public string? TemplateVersion { get; private set; }

    /// <summary>The ids of the documents the answer drew on, as a JSON array. Never text.</summary>
    public string? SourcesJson { get; private set; }

    public int? TokensIn { get; private set; }

    public int? TokensOut { get; private set; }

    public int? LatencyMs { get; private set; }

    /// <summary>The names of the guardrails that fired, separated by commas.</summary>
    public string? GuardrailFlags { get; private set; }

    /// <summary>
    /// The tool calls of the row, as JSON: one entry per call on a tool-call row (<c>tool</c>, <c>outcome</c>, <c>ms</c>, <c>args</c> as a
    /// shape), or the tools a turn used (<c>tool</c>, <c>status</c>) on a chat turn row. Names, outcomes, durations and ids: never typed text.
    /// </summary>
    public string? ToolCallsJson { get; private set; }

    public static AuditLog Record(
        DateTimeOffset occurredAt,
        Guid? userId,
        string action,
        AuditOutcome outcome,
        string? resourceType,
        string? resourceId,
        string? correlationId,
        string? details,
        AuditAiDetails? ai = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);

        return new AuditLog
        {
            Id = Guid.NewGuid(),
            OccurredAt = occurredAt,
            UserId = userId,
            Action = Truncate(action, MaxActionLength)!,
            Outcome = outcome,
            ResourceType = Truncate(resourceType, MaxResourceTypeLength),
            ResourceId = Truncate(resourceId, MaxResourceIdLength),
            CorrelationId = Truncate(correlationId, MaxCorrelationIdLength),
            Details = Truncate(details, MaxDetailsLength),
            Intent = Truncate(ai?.Intent, MaxIntentLength),
            Model = Truncate(ai?.Model, MaxModelLength),
            TemplateVersion = Truncate(ai?.TemplateVersion, MaxTemplateVersionLength),
            SourcesJson = ai?.SourcesJson, // a JSON array of ids: never cut, or it would stop being JSON (the caller bounds it)
            TokensIn = ai?.TokensIn,
            TokensOut = ai?.TokensOut,
            LatencyMs = ai?.LatencyMs,
            GuardrailFlags = Truncate(ai?.GuardrailFlags, MaxGuardrailFlagsLength),
            // JSON: never cut. A value that does not fit the column is dropped, which is better than a row that cannot be saved or parsed.
            ToolCallsJson = ai?.ToolCallsJson is { Length: <= MaxToolCallsJsonLength } toolCalls ? toolCalls : null,
        };
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}
