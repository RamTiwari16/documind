using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Identity;

/// <summary>
/// Rotating refresh (ADR-002). Every use of a token replaces it. Presenting a token that was already replaced means a
/// copy exists somewhere it should not, so the whole login (token family) is revoked.
/// A locked-out user MAY refresh: lock-out exists to stop password guessing, and refresh tokens are 256-bit secrets, so
/// blocking them would only let anyone end a victim's session by failing logins for their email.
/// </summary>
public sealed class RefreshCommandHandler(
    IUserAccountService accounts,
    IAccessTokenService tokens,
    IAuthSettings settings,
    IAppDbContext db,
    IAuditTrail audit,
    IClock clock) : ICommandHandler<RefreshCommand, AuthTokens>
{
    private const int MaxAttempts = 3;

    private static Result<AuthTokens> Fail() => Result.Failure<AuthTokens>(IdentityErrors.InvalidRefreshToken);

    public async Task<Result<AuthTokens>> Handle(RefreshCommand command, CancellationToken cancellationToken)
    {
        // Junk never costs a query, an audit row or a hash.
        if (!RefreshTokenSecret.LooksValid(command.RefreshToken))
        {
            return Fail();
        }

        var hash = RefreshTokenSecret.Hash(command.RefreshToken!);
        var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
        var now = clock.UtcNow;

        // A well-shaped value nobody issued: there is no one to attribute it to, and an anonymous caller must not be able
        // to grow the audit table with guesses (the request log and the rate limit already cover it).
        if (token is null)
        {
            return Fail();
        }

        if (token.IsRevoked)
        {
            if (!token.WasRotated)
            {
                return await RejectAsync(token.UserId, "revoked", cancellationToken);
            }

            await RevokeFamilyAndRecordAsync(
                token.FamilyId,
                new AuditEntry(
                    AuditActions.TokenReuseDetected,
                    AuditOutcome.Denied,
                    token.UserId,
                    "RefreshTokenFamily",
                    token.FamilyId.ToString(),
                    "reason=rotated_token_presented_again;family_revoked=true"),
                cancellationToken);
            return Fail();
        }

        if (token.IsExpired(now))
        {
            return await RejectAsync(token.UserId, "expired", cancellationToken);
        }

        if (token.IsSessionCapReached(now, settings.MaxSessionLifetime))
        {
            await RevokeFamilyAndRecordAsync(token.FamilyId, RefreshFailed(token.UserId, "session_expired"), cancellationToken);
            return Fail();
        }

        var account = await accounts.FindByIdAsync(token.UserId, cancellationToken);
        if (account is null)
        {
            await RevokeFamilyAndRecordAsync(token.FamilyId, RefreshFailed(token.UserId, "user_unavailable"), cancellationToken);
            return Fail();
        }

        var rawRefreshToken = RefreshTokenSecret.NewRaw();
        var successor = token.Rotate(RefreshTokenSecret.Hash(rawRefreshToken), now, settings.RefreshTokenLifetime, settings.MaxSessionLifetime);
        db.RefreshTokens.Add(successor);
        audit.Record(new AuditEntry(AuditActions.TokenRefreshed, AuditOutcome.Success, account.Id, "User", account.Id.ToString()));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A parallel request rotated or revoked this token first. Only one rotation may win. This is NOT "the session
            // is dead" (the winner's new cookie is the live one), so the endpoint must not clear the cookie.
            return Result.Failure<AuthTokens>(IdentityErrors.RefreshConflict);
        }

        return new AuthTokens(tokens.Issue(account), rawRefreshToken, successor.ExpiresAt, account.ToProfile());
    }

    private static AuditEntry RefreshFailed(Guid userId, string reason) =>
        new(AuditActions.RefreshFailed, AuditOutcome.Failure, userId, "User", userId.ToString(), $"reason={reason}");

    private async Task<Result<AuthTokens>> RejectAsync(Guid userId, string reason, CancellationToken cancellationToken)
    {
        audit.Record(RefreshFailed(userId, reason));
        await db.SaveChangesAsync(cancellationToken);
        return Fail();
    }

    /// <summary>
    /// Revokes every active token of the family and records why, in one save. Retries from fresh data when it loses a race
    /// with a concurrent rotation or logout, so the family really ends.
    /// </summary>
    private async Task RevokeFamilyAndRecordAsync(Guid familyId, AuditEntry entry, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var active = await db.RefreshTokens
                .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
                .ToListAsync(cancellationToken);

            var now = clock.UtcNow;
            foreach (var member in active)
            {
                member.Revoke(now);
            }

            audit.Record(entry);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                db.ClearChangeTracker();
            }
        }
    }
}
