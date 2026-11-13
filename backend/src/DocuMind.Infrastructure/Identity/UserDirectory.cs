using DocuMind.Application.Contracts.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Identity;

/// <summary>What other modules (Folders) may ask about users.</summary>
public sealed class UserDirectory(AppDbContext db) : IUserDirectory
{
    public async Task<IReadOnlyList<UserSummary>> FindByIdsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await (
            from user in db.Users.AsNoTracking()
            where ids.Contains(user.Id)
            join userRole in db.UserRoles on user.Id equals userRole.UserId
            join role in db.Roles on userRole.RoleId equals role.Id
            select new { user.Id, user.Email, user.DisplayName, RoleName = role.Name })
            .ToListAsync(cancellationToken);

        var summaries = new List<UserSummary>(rows.Count);
        foreach (var row in rows)
        {
            if (RoleNames.TryParse(row.RoleName, out var role))
            {
                summaries.Add(new UserSummary(row.Id, row.Email ?? string.Empty, row.DisplayName, role));
            }
        }

        return summaries;
    }

    public Task<UserContext?> GetContextAsync(Guid id, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking()
            .Where(user => user.Id == id)
            .Select(user => new UserContext(user.Id, user.DisplayName, user.Department, user.Language))
            .FirstOrDefaultAsync(cancellationToken);
}
