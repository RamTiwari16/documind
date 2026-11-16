using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Audit;

/// <param name="Action">Matches actions that START with this text, so "auth." lists every auth event.</param>
[RequiresRole(Role.Admin)]
public sealed record ListAuditLogsQuery(
    Guid? UserId = null,
    string? Action = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize);

/// <summary>The last eight fields are filled for AI turns only (ids, counts, flags and timings: never the question or the answer).</summary>
public sealed record AuditLogItem(
    Guid Id,
    DateTimeOffset OccurredAt,
    Guid? UserId,
    string Action,
    AuditOutcome Outcome,
    string? ResourceType,
    string? ResourceId,
    string? CorrelationId,
    string? Details,
    string? Intent = null,
    string? Model = null,
    string? TemplateVersion = null,
    string? SourcesJson = null,
    int? TokensIn = null,
    int? TokensOut = null,
    int? LatencyMs = null,
    string? GuardrailFlags = null);
