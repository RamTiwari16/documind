using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Folders;

/// <summary>The folders a user may read, with their write flag, from the same rule as every folder endpoint (ADR-003).</summary>
public sealed class FolderCatalog(IAppDbContext db) : IFolderCatalog
{
    public async Task<IReadOnlyList<AccessibleFolder>> ListReadableAsync(Guid userId, Role role, CancellationToken cancellationToken)
    {
        if (role == Role.Admin)
        {
            var all = await db.Folders.Select(f => new AccessibleFolder(f.Id, f.Name, true)).ToListAsync(cancellationToken);
            return all.OrderBy(f => f.Id).ToList();
        }

        // Start from the caller's own grants: with no grant the result is empty, never "everything".
        var grants = await db.FolderPermissions
            .Where(g => g.UserId == userId)
            .Join(db.Folders, g => g.FolderId, f => f.Id, (g, f) => new { f.Id, f.Name, g.Access })
            .ToListAsync(cancellationToken);

        return grants
            .Select(g => (g.Id, g.Name, Access: FolderAccessPolicy.Evaluate(role, g.Access)))
            .Where(g => g.Access.CanRead)
            .Select(g => new AccessibleFolder(g.Id, g.Name, g.Access.CanWrite))
            .DistinctBy(f => f.Id)
            .OrderBy(f => f.Id)
            .ToList();
    }
}
