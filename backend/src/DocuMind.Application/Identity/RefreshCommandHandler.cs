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
/// </summary>
public sealed class RefreshCommandHandler(
    IUserAccountService accounts,
    IAccessTokenService tokens,
    IAuthSettings settings,
    IAppDbContext db,
    IAuditTrail audit,
    IClock clock) : ICommandHandler<RefreshCommand, AuthTokens>
{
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

        if (token is null)
        {
            return await RejectAsync(null, "unknown", cancellationToken);
        }

        if (token.IsRevoked)
        {
            if (!token.WasRotated)
            {
                return await RejectAsync(token.UserId, "revoked", cancellationToken);
            }

            await RevokeFamilyAsync(token.FamilyId, now, cancellationToken);
            audit.Record(new AuditEntry(
                AuditActions.TokenReuseDetected,
                AuditOutcome.Denied,
                token.UserId,
                "RefreshTokenFamily",
                token.FamilyId.ToString(),
                "reason=rotated_token_presented_again;family_revoked=true"));
            await db.SaveChangesAsync(cancellationToken);
            return Fail();
        }

        if (token.IsExpired(now))
        {
            return await RejectAsync(token.UserId, "expired", cancellationToken);
        }

        var account = await accounts.FindByIdAsync(token.UserId, cancellationToken);
        if (account is null)
        {
            await RevokeFamilyAsync(token.FamilyId, now, cancellationToken);
            return await RejectAsync(token.UserId, "user_unavailable", cancellationToken);
        }

        if (account.IsLockedOut)
        {
            // No new tokens while locked out, but the session itself is left alone: otherwise anyone could end a
            // victim's session just by failing logins for their email.
            return await RejectAsync(token.UserId, "locked_out", cancellationToken);
        }

        var rawRefreshToken = RefreshTokenSecret.NewRaw();
        var successor = token.Rotate(RefreshTokenSecret.Hash(rawRefreshToken), now, settings.RefreshTokenLifetime);
        db.RefreshTokens.Add(successor);
        audit.Record(new AuditEntry(AuditActions.TokenRefreshed, AuditOutcome.Success, account.Id, "User", account.Id.ToString()));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A parallel request rotated this token first. Only one rotation may win.
            return Fail();
        }

        return new AuthTokens(tokens.Issue(account), rawRefreshToken, successor.ExpiresAt, account.ToProfile());
    }

    private async Task<Result<AuthTokens>> RejectAsync(Guid? userId, string reason, CancellationToken cancellationToken)
    {
        audit.Record(new AuditEntry(AuditActions.RefreshFailed, AuditOutcome.Failure, userId, "User", userId?.ToString(), $"reason={reason}"));
        await db.SaveChangesAsync(cancellationToken);
        return Fail();
    }

    private async Task RevokeFamilyAsync(Guid familyId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var active = await db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ToListAsync(cancellationToken);

        foreach (var member in active)
        {
            member.Revoke(now);
        }
    }
}
