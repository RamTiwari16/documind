using DocuMind.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Audit;

public interface IAuditSettings
{
    /// <summary>Audit rows older than this are purged. Null (the default) keeps them for ever.</summary>
    TimeSpan? Retention { get; }
}

/// <summary>
/// The audit retention setting of spec component 19: rows older than <c>Audit:RetentionDays</c> are removed, nothing else is
/// touched, and with the setting at 0 (the default) nothing is ever removed. A system job, not a use case: nobody is signed in,
/// and it deliberately writes no audit row about itself.
/// </summary>
public sealed class AuditRetentionPurger(IAppDbContext db, IClock clock, IAuditSettings settings)
{
    public const int BatchSize = 500;

    /// <summary>Removes one batch of the oldest expired rows and returns how many it removed. A full batch means there may be more.</summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        if (settings.Retention is not { } retention)
        {
            return 0;
        }

        var cutoff = clock.UtcNow - retention;
        var expired = await db.AuditLogs
            .Where(a => a.OccurredAt < cutoff)
            .OrderBy(a => a.OccurredAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (expired.Count == 0)
        {
            return 0;
        }

        foreach (var row in expired)
        {
            db.AuditLogs.Remove(row);
        }

        await db.SaveChangesAsync(cancellationToken);
        return expired.Count;
    }
}
