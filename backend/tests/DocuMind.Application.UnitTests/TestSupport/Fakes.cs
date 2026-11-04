using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.TestSupport;

internal sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;

    public static FakeClock At2026() => new(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
}

internal sealed class TestCurrentUser : ICurrentUser
{
    public bool IsAuthenticated => UserId is not null;

    public Guid? UserId { get; set; }

    public Role? Role { get; set; }

    public static TestCurrentUser Anonymous() => new();

    public static TestCurrentUser As(Role role, Guid? id = null) => new() { UserId = id ?? Guid.NewGuid(), Role = role };
}

internal sealed class FixedCorrelation(string? id) : ICorrelationContext
{
    public string? CorrelationId { get; } = id;
}

/// <summary>Collects staged audit entries so tests can assert on exactly what was recorded.</summary>
internal sealed class RecordingAuditTrail : IAuditTrail
{
    public List<AuditEntry> Entries { get; } = [];

    public void Record(AuditEntry entry) => Entries.Add(entry);
}

internal sealed class FixedAuthSettings(TimeSpan lifetime, TimeSpan maxSession) : IAuthSettings
{
    public TimeSpan RefreshTokenLifetime { get; } = lifetime;

    public TimeSpan MaxSessionLifetime { get; } = maxSession;

    public static FixedAuthSettings SevenDays() => new(TimeSpan.FromDays(7), TimeSpan.FromDays(30));
}

internal static class Accounts
{
    public static UserAccount Make(Role role = Role.Viewer, string? email = null, bool locked = false, Guid? id = null) =>
        new(
            id ?? Guid.NewGuid(),
            email ?? $"{role.ToString().ToLowerInvariant()}@documind.test",
            $"{role} User",
            role,
            "Compliance",
            "en",
            Guid.NewGuid().ToString("N"),
            locked);
}
