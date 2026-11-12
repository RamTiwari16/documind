using Microsoft.Extensions.Hosting;

namespace DocuMind.Infrastructure.Identity;

/// <summary>Makes the dummy hash while the host starts, so no request pays for it and a failure stops the host.</summary>
public sealed class DummyPasswordHashWarmUp(DummyPasswordHash dummy) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = dummy.Value;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
