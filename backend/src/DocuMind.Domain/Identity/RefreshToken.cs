namespace DocuMind.Domain.Identity;

/// <summary>
/// One refresh token. Tokens of one login form a family; rotating moves the login to a new token and revokes the old one.
/// Presenting an already-rotated token means it was stolen or replayed, so the caller revokes the whole family.
/// </summary>
public sealed class RefreshToken
{
    private RefreshToken()
    {
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public Guid FamilyId { get; private set; }

    public string TokenHash { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public Guid? ReplacedById { get; private set; }

    /// <summary>Optimistic-concurrency token: two parallel rotations of one token cannot both win.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public bool IsRevoked => RevokedAt is not null;

    /// <summary>True when the token was replaced by a successor (as opposed to revoked by logout or an admin action).</summary>
    public bool WasRotated => ReplacedById is not null;

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    public bool IsActive(DateTimeOffset now) => !IsRevoked && !IsExpired(now);

    public static RefreshToken Issue(Guid userId, Guid familyId, string tokenHash, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);

        return new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            FamilyId = familyId,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        };
    }

    public void Revoke(DateTimeOffset now) => RevokedAt ??= now;

    public RefreshToken Rotate(string newTokenHash, DateTimeOffset now, TimeSpan lifetime)
    {
        if (!IsActive(now))
        {
            throw new InvalidOperationException("Only an active refresh token can be rotated.");
        }

        var successor = Issue(UserId, FamilyId, newTokenHash, now, lifetime);
        Revoke(now);
        ReplacedById = successor.Id;
        return successor;
    }
}
