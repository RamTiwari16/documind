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
    private static readonly TimeSpan MaxSession = TimeSpan.FromDays(30);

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
    public async Task An_unknown_token_fails_without_an_audit_row_so_anonymous_guesses_cannot_fill_the_audit_log()
    {
        var result = await Refresh(RefreshTokenSecret.NewRaw());

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        _audit.Entries.ShouldBeEmpty();
        _db.SaveCalls.ShouldBe(0);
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
        var second = first.Rotate(RefreshTokenSecret.Hash("second"), _clock.UtcNow, Lifetime, MaxSession);
        var third = second.Rotate(RefreshTokenSecret.Hash("third"), _clock.UtcNow, Lifetime, MaxSession);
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
        var successor = reused.Rotate(RefreshTokenSecret.Hash("next"), _clock.UtcNow, Lifetime, MaxSession);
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
    public async Task A_locked_out_user_can_still_refresh_an_established_session()
    {
        // Lock-out stops password guessing. If it also stopped refresh, anyone could end a victim's session by failing logins.
        var (raw, token) = Seed();
        _accounts.FindByIdAsync(_account.Id, Arg.Any<CancellationToken>()).Returns(_account with { IsLockedOut = true });

        var result = await Refresh(raw);

        result.IsSuccess.ShouldBeTrue();
        token.WasRotated.ShouldBeTrue();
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
    public async Task The_loser_of_two_parallel_refreshes_gets_a_conflict_not_a_dead_session()
    {
        var (raw, _) = Seed();
        _db.SaveException = new DbUpdateConcurrencyException("someone else rotated it first");

        var result = await Refresh(raw);

        // A distinct error: the endpoint must NOT clear the cookie, because the winner's new cookie is the live one.
        result.Error.ShouldBe(IdentityErrors.RefreshConflict);
        result.Error.Type.ShouldBe(DocuMind.Domain.Common.ErrorType.Conflict);
    }

    [Fact]
    public async Task Reuse_detection_still_revokes_the_family_when_it_loses_a_race_with_a_rotation()
    {
        var family = Guid.NewGuid();
        var (rawFirst, first) = Seed(family);
        var second = first.Rotate(RefreshTokenSecret.Hash("second"), _clock.UtcNow, Lifetime, MaxSession);
        _db.RefreshTokens.Add(second);

        // While we were revoking the live token (second), its owner refreshed it: the database now holds a third, live token.
        var committedFirst = RefreshToken.Issue(_account.Id, family, RefreshTokenSecret.Hash(rawFirst), _clock.UtcNow, Lifetime);
        var committedSecond = committedFirst.Rotate(RefreshTokenSecret.Hash("second"), _clock.UtcNow, Lifetime, MaxSession);
        var committedThird = committedSecond.Rotate(RefreshTokenSecret.Hash("third"), _clock.UtcNow, Lifetime, MaxSession);
        _db.SaveFailuresOnce.Enqueue(new DbUpdateConcurrencyException("the live token was rotated while we revoked"));
        _db.OnClearTracker = () =>
        {
            _db.RefreshTokens.Clear();
            foreach (var t in new[] { committedFirst, committedSecond, committedThird }) { _db.RefreshTokens.Add(t); }
        };

        var result = await Refresh(rawFirst);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        _db.SaveCalls.ShouldBe(2);
        _db.ClearTrackerCalls.ShouldBe(1);
        committedThird.IsRevoked.ShouldBeTrue(); // the retry reached the token that did not exist when we first looked
        _audit.Entries.ShouldContain(e => e.Action == AuditActions.TokenReuseDetected);
    }

    [Fact]
    public async Task A_login_older_than_the_session_cap_cannot_be_refreshed_however_recently_it_was_used()
    {
        var raw = RefreshTokenSecret.NewRaw();
        var old = RefreshToken.Issue(_account.Id, Guid.NewGuid(), RefreshTokenSecret.Hash(raw), _clock.UtcNow.AddDays(-31), TimeSpan.FromDays(60));
        _db.RefreshTokens.Add(old);

        var result = await Refresh(raw);

        result.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        old.IsRevoked.ShouldBeTrue();
        _audit.Entries.ShouldHaveSingleItem().Details.ShouldNotBeNull().ShouldContain("session_expired");
        _tokens.DidNotReceiveWithAnyArgs().Issue(default!);
    }

    [Fact]
    public async Task A_refreshed_token_never_outlives_the_session_cap()
    {
        var raw = RefreshTokenSecret.NewRaw();
        var started = _clock.UtcNow.AddDays(-28);
        _db.RefreshTokens.Add(RefreshToken.Issue(_account.Id, Guid.NewGuid(), RefreshTokenSecret.Hash(raw), started, TimeSpan.FromDays(60)));

        var result = await Refresh(raw);

        result.Value.RefreshTokenExpiresAt.ShouldBe(started + MaxSession); // two days left, not seven
    }
}
