using Microsoft.Extensions.Hosting;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Runs the initializer as part of host start-up: AFTER the options guards (a bad signing key or origin stops the host before
/// the database is touched) and BEFORE the server accepts requests (nothing is served from an unmigrated database).
/// </summary>
internal sealed class DatabaseInitializerHostedService(DatabaseInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.RunAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
