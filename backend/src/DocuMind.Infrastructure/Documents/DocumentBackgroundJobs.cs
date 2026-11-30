using DocuMind.Application.Documents;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Documents;

/// <summary>
/// Publishes the outbox on a short timer. A full batch means there may be more, so it goes round again at once. A failure
/// (the broker is down, the database blips) is logged and the next tick tries again: the messages are in the database.
/// </summary>
public sealed partial class OutboxDispatcherJob(
    IServiceScopeFactory scopes, IOptions<DocumentOptions> options, DatabaseReadiness readiness, ILogger<OutboxDispatcherJob> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.BackgroundJobs)
        {
            return;
        }

        // Not before the start-up migrations are done: the outbox table may not exist yet.
        if (!await readiness.WaitUntilReadyAsync(stoppingToken))
        {
            return;
        }

        using var timer = new PeriodicTimer(settings.DispatchInterval);
        do
        {
            try
            {
                int published;
                do
                {
                    using var scope = scopes.CreateScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatchService>();
                    published = await dispatcher.DispatchDueAsync(settings.DispatchBatchSize, stoppingToken);
                    if (dispatcher.LastFailure is { } failure)
                    {
                        // Not silent: with the broker down (or RabbitMq:Enabled=false) documents would otherwise just time out.
                        LogPublishFailed(logger, failure);
                    }
                }
                while (published == settings.DispatchBatchSize && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogDispatchFailed(logger, exception.GetType().Name);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dispatching the outbox failed ({Reason}); it will be tried again.")]
    private static partial void LogDispatchFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An outbox message could not be published ({Reason}); it will be retried with a growing delay.")]
    private static partial void LogPublishFailed(ILogger logger, string reason);
}

/// <summary>Fails the documents that nobody is going to answer for (see <see cref="StuckDocumentSweeper"/>), once a minute.</summary>
public sealed partial class StuckDocumentSweeperJob(
    IServiceScopeFactory scopes, IOptions<DocumentOptions> options, DatabaseReadiness readiness, ILogger<StuckDocumentSweeperJob> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.BackgroundJobs)
        {
            return;
        }

        if (!await readiness.WaitUntilReadyAsync(stoppingToken))
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Value.SweepInterval);
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var swept = await scope.ServiceProvider.GetRequiredService<StuckDocumentSweeper>().SweepAsync(stoppingToken);
                if (swept > 0)
                {
                    LogSwept(logger, swept);
                }

                await scope.ServiceProvider.GetRequiredService<OutboxPurger>().PurgeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogSweepFailed(logger, exception.GetType().Name);
            }
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} document(s) were failed as timed out.")]
    private static partial void LogSwept(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sweeping stuck documents failed ({Reason}); it will be tried again.")]
    private static partial void LogSweepFailed(ILogger logger, string reason);
}
