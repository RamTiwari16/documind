using DocuMind.Application.Audit;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Audit;

public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    /// <summary>Audit rows older than this many days are purged. 0 (the default) keeps every row for ever.</summary>
    public int RetentionDays { get; set; }

    /// <summary>How often the purge runs.</summary>
    public TimeSpan PurgeInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The purge job. With <see cref="RetentionDays"/> at 0 it does nothing either way.</summary>
    public bool BackgroundJobs { get; set; } = true;
}

internal sealed class AuditOptionsValidator : IValidateOptions<AuditOptions>
{
    public const int MaxRetentionDays = 36_500;

    public ValidateOptionsResult Validate(string? name, AuditOptions options)
    {
        var failures = new List<string>();
        if (options.RetentionDays is < 0 or > MaxRetentionDays)
        {
            failures.Add($"Audit:RetentionDays must be between 0 (keep for ever) and {MaxRetentionDays}.");
        }

        if (options.PurgeInterval < TimeSpan.FromMinutes(1))
        {
            failures.Add("Audit:PurgeInterval must be at least one minute.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal sealed class AuditSettings(IOptions<AuditOptions> options) : IAuditSettings
{
    public TimeSpan? Retention => options.Value.RetentionDays > 0 ? TimeSpan.FromDays(options.Value.RetentionDays) : null;
}

/// <summary>
/// Purges audit rows older than <c>Audit:RetentionDays</c>, one batch after another until none are left. Hosted like the outbox
/// purge and the stuck-document sweeper: a failure (the database blips) is logged and the next round tries again.
/// </summary>
public sealed partial class AuditRetentionJob(
    IServiceScopeFactory scopes, IOptions<AuditOptions> options, DatabaseReadiness readiness, ILogger<AuditRetentionJob> logger)
    : BackgroundService
{
    /// <summary>A purge that has this many full batches in a row is stopped for this round (it continues on the next one).</summary>
    private const int MaxBatchesPerRound = 200;

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.BackgroundJobs || settings.RetentionDays <= 0)
        {
            return;
        }

        try
        {
            // Not before the start-up migrations are done, and not at the very start either.
            if (!await readiness.WaitUntilReadyAsync(stoppingToken))
            {
                return;
            }

            await Task.Delay(settings.PurgeInterval < StartupDelay ? settings.PurgeInterval : StartupDelay, stoppingToken);
            using var timer = new PeriodicTimer(settings.PurgeInterval);
            do
            {
                await PurgeOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private async Task PurgeOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            var purged = 0;
            for (var batch = 0; batch < MaxBatchesPerRound; batch++)
            {
                using var scope = scopes.CreateScope();
                var removed = await scope.ServiceProvider.GetRequiredService<AuditRetentionPurger>().PurgeAsync(stoppingToken);
                purged += removed;
                if (removed < AuditRetentionPurger.BatchSize)
                {
                    break;
                }
            }

            if (purged > 0)
            {
                LogPurged(logger, purged, options.Value.RetentionDays);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogPurgeFailed(logger, exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} audit row(s) older than {Days} day(s) were purged.")]
    private static partial void LogPurged(ILogger logger, int count, int days);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Purging old audit rows failed ({Reason}); it will be tried again.")]
    private static partial void LogPurgeFailed(ILogger logger, string reason);
}
