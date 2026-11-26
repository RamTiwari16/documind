using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// The per-call look at a user for the tool endpoint (M6): does the user exist, are they free of a lock-out, and which role do they have
/// NOW. It reads the database every time and caches nothing, so a role change or a lock-out is in force on the very next tool call.
/// </summary>
public sealed class ActiveUsers(AppDbContext db, IClock clock) : IActiveUsers
{
    public async Task<ActiveUser?> FindAsync(Guid userId, CancellationToken cancellationToken)
    {
        var row = await (
            from user in db.Users.AsNoTracking()
            where user.Id == userId
            join userRole in db.UserRoles on user.Id equals userRole.UserId
            join role in db.Roles on userRole.RoleId equals role.Id
            select new { user.Id, user.LockoutEnabled, user.LockoutEnd, RoleName = role.Name })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null || !RoleNames.TryParse(row.RoleName, out var parsed))
        {
            return null;
        }

        // The same rule as the login: locked while the lock-out is enabled and has not ended.
        var locked = row is { LockoutEnabled: true, LockoutEnd: { } end } && end >= clock.UtcNow;
        return locked ? null : new ActiveUser(row.Id, parsed);
    }
}
