using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Identity;

namespace DocuMind.Application.UnitTests.Identity;

/// <summary>Acceptance criterion A3 and the logout audit event.</summary>
public class LogoutCommandHandlerTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private readonly FakeDb _db = new();
    private readonly RecordingAuditTrail _audit = new();
    private readonly FakeClock _clock = FakeClock.At2026();
    private readonly Guid _userId = Guid.NewGuid();

    private Task<DocuMind.Domain.Common.Result> Logout(string? raw) =>
        new LogoutCommandHandler(_db.Context, _audit, _clock).Handle(new LogoutCommand(raw), CancellationToken.None);

    private (string Raw, RefreshToken Token) Seed(Guid? family = null)
    {
        var raw = RefreshTokenSecret.NewRaw();
        var token = RefreshToken.Issue(_userId, family ?? Guid.NewGuid(), RefreshTokenSecret.Hash(raw), _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(token);
        return (raw, token);
    }

    [Fact]
    public async Task Logout_revokes_every_active_token_of_the_family_and_audits_it()
    {
        var family = Guid.NewGuid();
        var (raw, current) = Seed(family);
        var earlier = RefreshToken.Issue(_userId, family, RefreshTokenSecret.Hash("x"), _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(earlier);

        var result = await Logout(raw);

        result.IsSuccess.ShouldBeTrue();
        current.IsRevoked.ShouldBeTrue();
        earlier.IsRevoked.ShouldBeTrue();
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.Logout);
        entry.UserId.ShouldBe(_userId);
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Logout_ends_only_this_session_not_the_users_other_devices()
    {
        var (raw, _) = Seed();
        var (_, otherDevice) = Seed();

        await Logout(raw);

        otherDevice.IsActive(_clock.UtcNow).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    public async Task Logout_without_a_usable_cookie_succeeds_and_does_nothing(string? raw)
    {
        var result = await Logout(raw);

        result.IsSuccess.ShouldBeTrue();
        _db.SaveCalls.ShouldBe(0);
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Logout_with_an_unknown_token_succeeds_without_an_audit_row()
    {
        var result = await Logout(RefreshTokenSecret.NewRaw());

        result.IsSuccess.ShouldBeTrue();
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Logging_out_twice_is_harmless()
    {
        var (raw, token) = Seed();
        await Logout(raw);
        var revokedAt = token.RevokedAt;

        var second = await Logout(raw);

        second.IsSuccess.ShouldBeTrue();
        token.RevokedAt.ShouldBe(revokedAt);
    }
}
