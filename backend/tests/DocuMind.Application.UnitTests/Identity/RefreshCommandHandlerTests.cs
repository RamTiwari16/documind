using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.UnitTests.Identity;

/// <summary>Acceptance criteria A2 and A9 (refresh events).</summary>
public class RefreshCommandHandlerTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private readonly FakeDb _db = new();
    private readonly RecordingAuditTrail _audit = new();
    private readonly FakeClock _clock = FakeClock.At2026();
    private readonly IUserAccountService _accounts = Substitute.For<IUserAccountService>();
    private readonly IAccessTokenService _tokens = Substitute.For<IAccessTokenService>();
    private readonly UserAccount _account = Accounts.Make(Role.Manager);

    public RefreshCommandHandlerTests()
    {
        _accounts.FindByIdAsync(_account.Id, Arg.Any<CancellationToken>()).Returns(_account);
        _tokens.Issue(Arg.Any<UserAccount>()).Returns(new AccessToken("fresh.jwt", _clock.UtcNow.AddMinutes(15)));
    }

    private RefreshCommandHandler Sut() =>
        new(_accounts, _tokens, FixedAuthSettings.SevenDays(), _db.Context, _audit, _clock);

    private Task<DocuMind.Domain.Common.Result<AuthTokens>> Refresh(string? raw) =>
        Sut().Handle(new RefreshCommand(raw), CancellationToken.None);

    private (string Raw, RefreshToken Token) Seed(Guid? family = null, DateTimeOffset? issuedAt = null)
    {
        var raw = RefreshTokenSecret.NewRaw();
        var token = RefreshToken.Issue(
            _account.Id, family ?? Guid.NewGuid(), RefreshTokenSecret.Hash(raw), issuedAt ?? _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(token);
        return (raw, token);
    }

    [Fact]
    public async Task A_valid_token_is_rotated_and_the_old_one_stops_working()
    {
        var (raw, old) = Seed();

        var result = await Refresh(raw);

        result.IsSuccess.ShouldBeTrue();
        old.IsRevoked.ShouldBeTrue();
        old.WasRotated.ShouldBeTrue();
        _db.RefreshTokens.Count.ShouldBe(2);
        var successor = _db.RefreshTokens.Single(t => t.Id != old.Id);
        successor.TokenHash.ShouldBe(RefreshTokenSecret.Hash(result.Value.RefreshToken));
        result.Value.RefreshToken.ShouldNotBe(raw);
        _db.RefreshTokens.ShouldAllBe(t => t.TokenHash != result.Value.RefreshToken);
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Rotation_keeps_the_token_family_and_issues_a_fresh_access_token()
    {
        var (raw, old) = Seed();

        var result = await Refresh(raw);

        _db.RefreshTokens.Single(t => t.Id != old.Id).FamilyId.ShouldBe(old.FamilyId);
        result.Value.AccessToken.Value.ShouldBe("fresh.jwt");
        result.Value.User.ShouldBe(_account.ToProfile());
        result.Value.RefreshTokenExpiresAt.ShouldBe(_clock.UtcNow + Lifetime);
    }

    [Fact]
    public async Task The_access_token_is_built_from_the_current_account_not_from_the_old_token()
    {
        var (raw, _) = Seed();

        await Refresh(raw);

        _tokens.Received(1).Issue(_account);
    }

    [Fact]
    public async Task A_successful_rotation_is_audited()
    {
        var (raw, _) = Seed();

        await Refresh(raw);

        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.TokenRefreshed);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(_account.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-real-token")]
    public async Task A_missing_or_malformed_token_fails_without_touching_the_database(string? raw)
    {
        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        _db.SaveCalls.ShouldBe(0);
        _db.RefreshTokens.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unknown_token_fails_and_is_audited_without_a_user()
    {
        var result = await Refresh(RefreshTokenSecret.NewRaw());

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.RefreshFailed);
        entry.UserId.ShouldBeNull();
    }

    [Fact]
    public async Task An_expired_token_fails_and_is_not_rotated()
    {
        var (raw, token) = Seed(issuedAt: _clock.UtcNow.AddDays(-8));

        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        token.IsRevoked.ShouldBeFalse();
        _db.RefreshTokens.Count.ShouldBe(1);
        _audit.Entries.ShouldHaveSingleItem().Details.ShouldNotBeNull().ShouldContain("expired");
    }

    [Fact]
    public async Task Reusing_a_rotated_token_revokes_the_whole_family_and_audits_the_reuse()
    {
        var family = Guid.NewGuid();
        var (rawFirst, first) = Seed(family);
        var second = first.Rotate(RefreshTokenSecret.Hash("second"), _clock.UtcNow, Lifetime);
        var third = second.Rotate(RefreshTokenSecret.Hash("third"), _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(second);
        _db.RefreshTokens.Add(third);

        var result = await Refresh(rawFirst);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        _db.RefreshTokens.ShouldAllBe(t => t.IsRevoked);
        third.IsActive(_clock.UtcNow).ShouldBeFalse();
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.TokenReuseDetected);
        entry.UserId.ShouldBe(_account.Id);
        entry.Outcome.ShouldBe(AuditOutcome.Denied);
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Reuse_detection_leaves_other_families_of_the_same_user_alone()
    {
        var (rawReused, reused) = Seed();
        var successor = reused.Rotate(RefreshTokenSecret.Hash("next"), _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(successor);
        var (_, otherDevice) = Seed();

        await Refresh(rawReused);

        otherDevice.IsActive(_clock.UtcNow).ShouldBeTrue();
    }

    [Fact]
    public async Task A_token_revoked_by_logout_fails_without_raising_the_reuse_alarm()
    {
        var (raw, token) = Seed();
        token.Revoke(_clock.UtcNow);

        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.RefreshFailed);
        entry.Details.ShouldNotBeNull().ShouldContain("revoked");
    }

    [Fact]
    public async Task A_locked_out_user_cannot_refresh_but_the_session_is_not_destroyed()
    {
        var (raw, token) = Seed();
        _accounts.FindByIdAsync(_account.Id, Arg.Any<CancellationToken>()).Returns(_account with { IsLockedOut = true });

        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        token.IsRevoked.ShouldBeFalse();
        _tokens.DidNotReceiveWithAnyArgs().Issue(default!);
        _audit.Entries.ShouldHaveSingleItem().Details.ShouldNotBeNull().ShouldContain("locked_out");
    }

    [Fact]
    public async Task A_deleted_user_cannot_refresh()
    {
        var (raw, token) = Seed();
        _accounts.FindByIdAsync(_account.Id, Arg.Any<CancellationToken>()).Returns((UserAccount?)null);

        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        token.IsRevoked.ShouldBeTrue();
    }

    [Fact]
    public async Task Two_parallel_refreshes_cannot_both_succeed()
    {
        var (raw, _) = Seed();
        _db.SaveException = new DbUpdateConcurrencyException("someone else rotated it first");

        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
    }
}
