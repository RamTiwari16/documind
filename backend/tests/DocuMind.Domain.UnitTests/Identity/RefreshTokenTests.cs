using DocuMind.Domain.Identity;

namespace DocuMind.Domain.UnitTests.Identity;

public class RefreshTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxSession = TimeSpan.FromDays(30);
    private static readonly Guid UserId = Guid.NewGuid();

    private static RefreshToken NewToken(Guid? familyId = null) =>
        RefreshToken.Issue(UserId, familyId ?? Guid.NewGuid(), "hash-1", Now, Lifetime);

    [Fact]
    public void A_new_token_is_active_until_it_expires()
    {
        var token = NewToken();

        token.IsActive(Now).ShouldBeTrue();
        token.IsActive(Now + Lifetime - TimeSpan.FromSeconds(1)).ShouldBeTrue();
        token.ExpiresAt.ShouldBe(Now + Lifetime);
        token.UserId.ShouldBe(UserId);
    }

    [Fact]
    public void A_token_is_expired_from_the_expiry_instant_onwards()
    {
        var token = NewToken();

        token.IsExpired(Now + Lifetime).ShouldBeTrue();
        token.IsActive(Now + Lifetime).ShouldBeFalse();
    }

    [Fact]
    public void Revoking_a_token_makes_it_inactive_and_keeps_the_first_revocation_time()
    {
        var token = NewToken();

        token.Revoke(Now.AddMinutes(1));
        token.Revoke(Now.AddMinutes(5));

        token.IsRevoked.ShouldBeTrue();
        token.IsActive(Now.AddMinutes(2)).ShouldBeFalse();
        token.RevokedAt.ShouldBe(Now.AddMinutes(1));
        token.WasRotated.ShouldBeFalse();
    }

    [Fact]
    public void Rotating_revokes_the_old_token_and_issues_a_successor_in_the_same_family()
    {
        var family = Guid.NewGuid();
        var old = NewToken(family);

        var successor = old.Rotate("hash-2", Now.AddMinutes(10), Lifetime, MaxSession);

        old.IsRevoked.ShouldBeTrue();
        old.WasRotated.ShouldBeTrue();
        old.ReplacedById.ShouldBe(successor.Id);
        successor.FamilyId.ShouldBe(family);
        successor.UserId.ShouldBe(UserId);
        successor.TokenHash.ShouldBe("hash-2");
        successor.IsActive(Now.AddMinutes(10)).ShouldBeTrue();
        successor.ExpiresAt.ShouldBe(Now.AddMinutes(10) + Lifetime);
    }

    [Fact]
    public void Rotating_a_revoked_token_is_refused()
    {
        var token = NewToken();
        token.Revoke(Now);

        Should.Throw<InvalidOperationException>(() => token.Rotate("hash-2", Now, Lifetime, MaxSession));
    }

    [Fact]
    public void Rotating_an_expired_token_is_refused()
    {
        var token = NewToken();

        Should.Throw<InvalidOperationException>(() => token.Rotate("hash-2", Now + Lifetime, Lifetime, MaxSession));
    }

    [Fact]
    public void Issue_rejects_an_empty_hash()
    {
        Should.Throw<ArgumentException>(() => RefreshToken.Issue(UserId, Guid.NewGuid(), " ", Now, Lifetime));
    }

    [Fact]
    public void Issue_rejects_a_non_positive_lifetime()
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => RefreshToken.Issue(UserId, Guid.NewGuid(), "hash", Now, TimeSpan.Zero));
    }

    [Fact]
    public void A_new_login_starts_a_session_that_a_rotation_does_not_restart()
    {
        var first = NewToken();
        var second = first.Rotate("h2", Now.AddDays(6), Lifetime, MaxSession);

        first.FamilyStartedAt.ShouldBe(Now);
        second.FamilyStartedAt.ShouldBe(Now);
    }

    [Fact]
    public void Rotation_extends_the_token_by_the_lifetime_but_never_past_the_absolute_session_cap()
    {
        // Used every 6 days for ever, a stolen token would never expire without this cap.
        var token = NewToken();
        var now = Now;
        var cap = Now + MaxSession;

        for (var i = 0; i < 4; i++)
        {
            now = now.AddDays(6);
            token = token.Rotate($"h{i}", now, Lifetime, MaxSession);
            token.ExpiresAt.ShouldBeLessThanOrEqualTo(cap);
        }

        token.ExpiresAt.ShouldBe(cap); // day 24 + 7 would be day 31, clamped to day 30
    }

    [Fact]
    public void The_session_cap_is_reached_once_the_family_is_older_than_the_limit()
    {
        var token = NewToken();

        token.IsSessionCapReached(Now + MaxSession - TimeSpan.FromSeconds(1), MaxSession).ShouldBeFalse();
        token.IsSessionCapReached(Now + MaxSession, MaxSession).ShouldBeTrue();
    }

    [Fact]
    public void Rotating_past_the_session_cap_is_refused()
    {
        var token = RefreshToken.Issue(UserId, Guid.NewGuid(), "h", Now, TimeSpan.FromDays(40));

        Should.Throw<InvalidOperationException>(() => token.Rotate("h2", Now + MaxSession, TimeSpan.FromDays(40), MaxSession));
    }

    [Fact]
    public void Rotate_rejects_a_non_positive_session_cap()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => NewToken().Rotate("h2", Now, Lifetime, TimeSpan.Zero));
    }
}
