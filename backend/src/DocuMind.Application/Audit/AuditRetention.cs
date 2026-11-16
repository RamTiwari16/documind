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

    /// <summary>How far ahead of "now" the newest audit row may be before the clock is considered unreliable (servers drift a little).</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    /// <summary>Removes one batch of the oldest expired rows and returns how many it removed. A full batch means there may be more.</summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        if (settings.Retention is not { } retention)
        {
            return 0;
        }

        var now = clock.UtcNow;

        // A clock that reads EARLIER than the newest row is not to be trusted (it was reset, or it jumped back): the cutoff computed
        // from it would be wrong, and a purge cannot be undone. Skip this round; the next one checks again.
        var newest = await db.AuditLogs.MaxAsync(a => (DateTimeOffset?)a.OccurredAt, cancellationToken);
        if (newest is { } latest && latest > now + ClockTolerance)
        {
            return 0;
        }

        var cutoff = now - retention;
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
