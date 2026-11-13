namespace DocuMind.Domain.Contracts.Audit;

/// <summary>
/// What an audit row of an AI turn records beyond the common fields (spec 4.6): which model and template answered, which
/// documents were the sources, how many tokens it cost and how long it took, and which guardrails fired. Ids, counts, names of
/// flags and timings only: never the question or the answer (there is no PII masking until M5, ADR-012).
/// </summary>
/// <param name="SourcesJson">A JSON array of document ids.</param>
/// <param name="GuardrailFlags">Flag names separated by commas.</param>
public sealed record AuditAiDetails(
    string? Intent = null,
    string? Model = null,
    string? TemplateVersion = null,
    string? SourcesJson = null,
    int? TokensIn = null,
    int? TokensOut = null,
    int? LatencyMs = null,
    string? GuardrailFlags = null);
