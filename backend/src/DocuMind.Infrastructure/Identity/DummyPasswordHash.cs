using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// A real password hash that nobody owns. Unknown emails and refused attempts verify against it so they spend what a real check
/// spends. It is made by the REGISTERED hasher (so it carries the configured cost: a dummy fixed at the default cost would leave
/// real accounts, once an operator raises the iteration count, about six times slower than unknown emails). The hasher is
/// scoped, hence the scope. It is made once at start-up (<see cref="DummyPasswordHashWarmUp"/>), so no request ever pays for it,
/// and a failure to make it stops the host instead of turning every later unknown-email login into a 500.
/// </summary>
public sealed class DummyPasswordHash(IServiceScopeFactory scopes)
{
    // PublicationOnly: if making the hash ever throws, the exception is not remembered and the next use tries again.
    private readonly Lazy<string> _value = new(
        () =>
        {
            using var scope = scopes.CreateScope();
            return scope.ServiceProvider.GetRequiredService<IPasswordHasher<ApplicationUser>>()
                .HashPassword(null!, "documind-timing-equaliser-1A");
        },
        LazyThreadSafetyMode.PublicationOnly);

    public string Value => _value.Value;
}

/// <summary>Makes the dummy hash while the host starts.</summary>
public sealed class DummyPasswordHashWarmUp(DummyPasswordHash dummy) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = dummy.Value;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
