using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Audit;

/// <summary>Stages audit rows in the current unit of work. It never saves: the caller commits change and audit together.
/// The actor is whatever the entry says (null for an unknown login): a signed-in caller who posts to an anonymous endpoint is not blamed.</summary>
public sealed class AuditTrail(IAppDbContext db, IClock clock, ICorrelationContext correlation) : IAuditTrail
{
    public void Record(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        db.AuditLogs.Add(AuditLog.Record(
            clock.UtcNow,
            entry.UserId, // never guessed from the caller: anonymous endpoints (login) must record who the ENTRY is about
            entry.Action,
            entry.Outcome,
            entry.ResourceType,
            entry.ResourceId,
            correlation.CorrelationId,
            entry.Details,
            entry.Ai));
    }
}

public sealed class ListAuditLogsQueryHandler(IAppDbContext db) : IQueryHandler<ListAuditLogsQuery, PagedResult<AuditLogItem>>
{
    public async Task<Result<PagedResult<AuditLogItem>>> Handle(ListAuditLogsQuery query, CancellationToken cancellationToken)
    {
        IQueryable<AuditLog> rows = db.AuditLogs.AsNoTracking();

        if (query.UserId is { } userId)
        {
            rows = rows.Where(a => a.UserId == userId);
        }

        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            var prefix = query.Action.Trim();
#pragma warning disable CA1310 // EF Core translates the culture-less overload to LIKE; the StringComparison overloads are not translatable.
            rows = rows.Where(a => a.Action.StartsWith(prefix));
#pragma warning restore CA1310
        }

        if (query.From is { } from)
        {
            rows = rows.Where(a => a.OccurredAt >= from);
        }

        if (query.To is { } to)
        {
            rows = rows.Where(a => a.OccurredAt <= to);
        }

        var total = await rows.CountAsync(cancellationToken);
        var items = await rows
            // Both keys descending: SQL Server can then walk IX_AuditLogs_OccurredAt backwards and stop after one page. A mixed
            // order (newest first, then Id ascending) forced a full sort of the whole table on every request (25 s at 11,500 rows).
            .OrderByDescending(a => a.OccurredAt)
            .ThenByDescending(a => a.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(a => new AuditLogItem(
                a.Id, a.OccurredAt, a.UserId, a.Action, a.Outcome, a.ResourceType, a.ResourceId, a.CorrelationId, a.Details,
                a.Intent, a.Model, a.TemplateVersion, a.SourcesJson, a.TokensIn, a.TokensOut, a.LatencyMs, a.GuardrailFlags, a.ToolCallsJson))
            .ToListAsync(cancellationToken);

        return new PagedResult<AuditLogItem>(items, query.Page, query.PageSize, total);
    }
}
