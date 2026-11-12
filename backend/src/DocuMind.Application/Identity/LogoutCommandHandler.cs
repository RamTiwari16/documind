using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Identity;

/// <summary>Ends this login (its whole token family). Idempotent: a missing or unknown cookie is still a success.</summary>
public sealed class LogoutCommandHandler(IAppDbContext db, IAuditTrail audit, IClock clock) : ICommandHandler<LogoutCommand>
{
    private const int MaxAttempts = 3;

    public async Task<Result> Handle(LogoutCommand command, CancellationToken cancellationToken)
    {
        if (!RefreshTokenSecret.LooksValid(command.RefreshToken))
        {
            return Result.Success();
        }

        var hash = RefreshTokenSecret.Hash(command.RefreshToken!);

        // A logout that races a refresh of the same token can lose the optimistic-concurrency check. It must not give up
        // (the session would silently survive): start again from what is in the database now.
        for (var attempt = 1; ; attempt++)
        {
            var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
            if (token is null)
            {
                return Result.Success();
            }

            var active = await db.RefreshTokens
                .Where(t => t.FamilyId == token.FamilyId && t.RevokedAt == null)
                .ToListAsync(cancellationToken);
            if (active.Count == 0)
            {
                return Result.Success();
            }

            var now = clock.UtcNow;
            foreach (var member in active)
            {
                member.Revoke(now);
            }

            audit.Record(new AuditEntry(AuditActions.Logout, AuditOutcome.Success, token.UserId, "User", token.UserId.ToString()));

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return Result.Success();
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                db.ClearChangeTracker();
            }
        }
    }
}
