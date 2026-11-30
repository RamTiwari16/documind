using Microsoft.Extensions.Hosting;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Runs the initializer as part of host start-up: AFTER the options guards (a bad signing key or origin stops the host before
/// the database is touched) and BEFORE the server accepts requests (nothing is served from an unmigrated database).
/// Then opens the <see cref="DatabaseReadiness"/> gate that the hosted jobs wait on. This service is registered after the jobs
/// (they start first and wait), so the gate, not the registration order, is what keeps them off an unmigrated database.
/// </summary>
public sealed class DatabaseInitializerHostedService(DatabaseInitializer initializer, DatabaseReadiness readiness) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await initializer.RunAsync(cancellationToken);
        }
        catch
        {
            readiness.MarkFailed(); // the host does not start; the jobs must not run against a half-initialised database
            throw;
        }

        readiness.MarkReady();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
