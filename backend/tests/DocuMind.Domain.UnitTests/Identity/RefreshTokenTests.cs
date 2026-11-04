using DocuMind.Domain.Identity;

namespace DocuMind.Domain.UnitTests.Identity;

public class RefreshTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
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

        var successor = old.Rotate("hash-2", Now.AddMinutes(10), Lifetime);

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

        Should.Throw<InvalidOperationException>(() => token.Rotate("hash-2", Now, Lifetime));
    }

    [Fact]
    public void Rotating_an_expired_token_is_refused()
    {
        var token = NewToken();

        Should.Throw<InvalidOperationException>(() => token.Rotate("hash-2", Now + Lifetime, Lifetime));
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
}
