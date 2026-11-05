using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// A real password hash that nobody owns. Unknown emails and refused attempts verify against it so they spend what a real check
/// spends. It is made by the REGISTERED hasher (so it carries the configured cost): a dummy fixed at the default cost would
/// leave real accounts, once an operator raises the iteration count, about six times slower than unknown emails. Made once, on
/// first use (the hasher is scoped, hence the scope).
/// </summary>
public sealed class DummyPasswordHash(IServiceScopeFactory scopes)
{
    private readonly Lazy<string> _value = new(() =>
    {
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IPasswordHasher<ApplicationUser>>()
            .HashPassword(null!, "documind-timing-equaliser-1A");
    });

    public string Value => _value.Value;
}
