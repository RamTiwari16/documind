using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Contracts.Tools;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Audit;

/// <summary>
/// Aggregates over the audit rows of a period (the Admin-only <c>get_audit_stats</c> tool, M6). Counts, sums and an average: it never
/// reads, keeps or returns a user, a resource id, a detail line or any text. Per-call tool rows are counted by the tool name in their
/// details (<c>tool=search_files</c>), which is a fixed name from the tool catalog or <c>unknown</c>.
/// </summary>
public sealed partial class AuditStatisticsService(IAppDbContext db) : IAuditStatistics
{
    /// <summary>The flags of at most this many turns are read: the period is at most 90 days, but a runaway table must not become a runaway query.</summary>
    private const int MaxFlagRows = 50_000;

    private static readonly string[] TurnActions =
    [
        AuditActions.ChatMessageAnswered, AuditActions.ChatMessageRefused, AuditActions.ChatNoRelevantChunks, AuditActions.ChatMessageFailed,
        AuditActions.ChatAnswerBlocked, AuditActions.ChatPermissionLeakBlocked,
    ];

    [GeneratedRegex(@"\Atool=(?<name>[a-z_]{1,40})(;|\z)")]
    private static partial Regex ToolName();

    public async Task<AuditStatistics> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var rows = db.AuditLogs.AsNoTracking().Where(a => a.OccurredAt >= from && a.OccurredAt <= to);
        var turns = rows.Where(a => TurnActions.Contains(a.Action));

        var byAction = await rows
            .GroupBy(a => a.Action)
            .Select(g => new { Action = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Action, g => g.Count, cancellationToken);
        int Count(string action) => byAction.GetValueOrDefault(action);

        var tokensIn = await turns.SumAsync(a => (long?)a.TokensIn, cancellationToken) ?? 0;
        var tokensOut = await turns.SumAsync(a => (long?)a.TokensOut, cancellationToken) ?? 0;
        var latency = await turns.AverageAsync(a => (double?)a.LatencyMs, cancellationToken) ?? 0;

        var flagLists = await turns
            .Where(a => a.GuardrailFlags != null)
            .Select(a => a.GuardrailFlags!)
            .Take(MaxFlagRows)
            .ToListAsync(cancellationToken);
        var topFlags = flagLists
            .SelectMany(list => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct())
            .GroupBy(flag => flag, StringComparer.Ordinal)
            .Select(g => new FlagCount(g.Key, g.Count()))
            .OrderByDescending(f => f.Count)
            .ThenBy(f => f.Flag, StringComparer.Ordinal)
            .Take(ToolLimits.MaxTopFlags)
            .ToList();

        var toolRows = await rows
            .Where(a => a.Action == AuditActions.ToolCalled || a.Action == AuditActions.ToolDenied || a.Action == AuditActions.ToolFailed)
            .GroupBy(a => a.Details)
            .Select(g => new { Details = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var byTool = toolRows
            .GroupBy(r => ToolName().Match(r.Details ?? string.Empty) is { Success: true } match ? match.Groups["name"].Value : "unknown")
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Count));

        return new AuditStatistics(
            from,
            to,
            new TurnCounts(
                Count(AuditActions.ChatMessageAnswered),
                Count(AuditActions.ChatMessageRefused),
                Count(AuditActions.ChatNoRelevantChunks),
                Count(AuditActions.ChatMessageFailed),
                Count(AuditActions.ChatAnswerBlocked) + Count(AuditActions.ChatPermissionLeakBlocked)),
            tokensIn,
            tokensOut,
            (int)Math.Round(latency),
            topFlags,
            new ToolCallCounts(byTool.Values.Sum(), byTool),
            new LoginCounts(Count(AuditActions.LoginSucceeded), Count(AuditActions.LoginFailed)));
    }
}
