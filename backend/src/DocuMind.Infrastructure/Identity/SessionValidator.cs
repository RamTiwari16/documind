using DocuMind.Application.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Identity;

/// <summary>The per-request check that keeps "role changed" and "session ended" effective immediately (ADR-002).</summary>
public sealed class SessionValidator(AppDbContext db) : ISessionValidator
{
    public async Task<bool> IsCurrentAsync(Guid userId, string securityStamp, CancellationToken cancellationToken)
    {
        var current = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.SecurityStamp)
            .FirstOrDefaultAsync(cancellationToken);

        // The token carries a fingerprint of the stamp, never the stamp itself.
        return current is not null && SecurityStampFingerprint.Matches(securityStamp, current);
    }
}
