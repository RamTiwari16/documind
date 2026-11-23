using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Folders;

/// <summary>The only implementation of "can this user do X in this folder", built on the pure FolderAccessPolicy.</summary>
public sealed class FolderAccessService(IAppDbContext db) : IFolderAccessService
{
    public async Task<FolderAccessResult> GetAccessAsync(Guid userId, Role role, Guid folderId, CancellationToken cancellationToken)
    {
        if (!await db.Folders.AnyAsync(f => f.Id == folderId, cancellationToken))
        {
            return new FolderAccessResult(false, FolderAccess.None);
        }

        if (role == Role.Admin)
        {
            return new FolderAccessResult(true, FolderAccessPolicy.Evaluate(role, null));
        }

        var grant = await db.FolderPermissions
            .Where(g => g.FolderId == folderId && g.UserId == userId)
            .Select(g => (FolderAccessLevel?)g.Access)
            .FirstOrDefaultAsync(cancellationToken);

        return new FolderAccessResult(true, FolderAccessPolicy.Evaluate(role, grant));
    }
}

/// <summary>The folders a user may read, from the same rule as every folder endpoint (ADR-003).</summary>
public sealed class ReadableFolders(IAppDbContext db) : IReadableFolders
{
    public async Task<IReadOnlyList<Guid>> GetReadableFolderIdsAsync(Guid userId, Role role, CancellationToken cancellationToken) =>
        (await GetReadableFoldersAsync(userId, role, cancellationToken)).Select(f => f.Id).ToList();

    /// <summary>One query path for both answers, so the ids and the named list can never disagree about what the user may read.</summary>
    public async Task<IReadOnlyList<ReadableFolder>> GetReadableFoldersAsync(Guid userId, Role role, CancellationToken cancellationToken)
    {
        if (role == Role.Admin)
        {
            var all = await db.Folders.Select(f => new ReadableFolder(f.Id, f.Name)).ToListAsync(cancellationToken);
            return all.OrderBy(f => f.Id).ToList();
        }

        // Start from the caller's own grants: with no grant the result is empty, never "everything". A grant on a folder that
        // is gone (it cannot be today) would not show up either: the folder must exist.
        var grants = await db.FolderPermissions
            .Where(g => g.UserId == userId)
            .Join(db.Folders, g => g.FolderId, f => f.Id, (g, f) => new { f.Id, f.Name, g.Access })
            .ToListAsync(cancellationToken);

        return grants
            .Where(g => FolderAccessPolicy.Evaluate(role, g.Access).CanRead)
            .Select(g => new ReadableFolder(g.Id, g.Name))
            .DistinctBy(f => f.Id)
            .OrderBy(f => f.Id)
            .ToList();
    }
}

public sealed class ListMyFoldersQueryHandler(ICurrentUser currentUser, IAppDbContext db)
    : IQueryHandler<ListMyFoldersQuery, IReadOnlyList<FolderSummary>>
{
    public async Task<Result<IReadOnlyList<FolderSummary>>> Handle(ListMyFoldersQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<IReadOnlyList<FolderSummary>>(CommonErrors.NotSignedIn);
        }

        if (role == Role.Admin)
        {
            var all = await db.Folders
                .OrderBy(f => f.Name)
                .Select(f => new FolderSummary(f.Id, f.Name, f.Description, true))
                .ToListAsync(cancellationToken);
            return all;
        }

        // Start from the caller's own grants: with no grant the result is empty, never "everything".
        var rows = await db.FolderPermissions
            .Where(g => g.UserId == userId)
            .Join(db.Folders, g => g.FolderId, f => f.Id, (g, f) => new { f.Id, f.Name, f.Description, g.Access })
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken);

        var visible = new List<FolderSummary>();
        foreach (var row in rows)
        {
            var access = FolderAccessPolicy.Evaluate(role, row.Access);
            if (access.CanRead)
            {
                visible.Add(new FolderSummary(row.Id, row.Name, row.Description, access.CanWrite));
            }
        }

        return visible;
    }
}

public sealed class GetFolderQueryHandler(ICurrentUser currentUser, IFolderAccessService accessService, IAppDbContext db)
    : IQueryHandler<GetFolderQuery, FolderDetail>
{
    public async Task<Result<FolderDetail>> Handle(GetFolderQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<FolderDetail>(CommonErrors.NotSignedIn);
        }

        // Re-checked here even though the endpoint has a policy: a handler must not trust its caller (defence in depth).
        var access = await accessService.GetAccessAsync(userId, role, query.FolderId, cancellationToken);
        if (!access.Exists || !access.Access.CanRead)
        {
            return Result.Failure<FolderDetail>(FolderErrors.NotFound);
        }

        var folder = await db.Folders.FirstOrDefaultAsync(f => f.Id == query.FolderId, cancellationToken);
        return folder is null
            ? Result.Failure<FolderDetail>(FolderErrors.NotFound)
            : new FolderDetail(folder.Id, folder.Name, folder.Description, access.Access.CanWrite, folder.CreatedAt);
    }
}

public sealed class CreateFolderCommandHandler(ICurrentUser currentUser, IAppDbContext db, IAuditTrail audit, IClock clock)
    : ICommandHandler<CreateFolderCommand, FolderSummary>
{
    public async Task<Result<FolderSummary>> Handle(CreateFolderCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure<FolderSummary>(CommonErrors.NotSignedIn);
        }

        var created = Folder.Create(command.Name, command.Description, userId, clock.UtcNow);
        if (created.IsFailure)
        {
            return Result.Failure<FolderSummary>(created.Error);
        }

        var folder = created.Value;
        // Case-insensitive on purpose ("HR" and "hr" are the same folder). The value is upper-cased INVARIANTLY here, and the
        // column side is SQL's UPPER() (EF translates ToUpper(), not ToUpperInvariant()), so no culture of the app is involved.
#pragma warning disable CA1304, CA1311, CA1862
        var upper = folder.Name.ToUpperInvariant();
        var nameTaken = await db.Folders.AnyAsync(f => f.Name.ToUpper() == upper, cancellationToken);
#pragma warning restore CA1304, CA1311, CA1862
        if (nameTaken)
        {
            return Result.Failure<FolderSummary>(FolderErrors.NameTaken);
        }

        db.Folders.Add(folder);
        audit.Record(new AuditEntry(AuditActions.FolderCreated, AuditOutcome.Success, userId, "Folder", folder.Id.ToString(), $"name={folder.Name}"));
        await db.SaveChangesAsync(cancellationToken);

        return new FolderSummary(folder.Id, folder.Name, folder.Description, true);
    }
}

public sealed class GetFolderPermissionsQueryHandler(IAppDbContext db, IUserDirectory users)
    : IQueryHandler<GetFolderPermissionsQuery, IReadOnlyList<FolderGrantEntry>>
{
    public async Task<Result<IReadOnlyList<FolderGrantEntry>>> Handle(GetFolderPermissionsQuery query, CancellationToken cancellationToken)
    {
        if (!await db.Folders.AnyAsync(f => f.Id == query.FolderId, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<FolderGrantEntry>>(FolderErrors.NotFound);
        }

        var grants = await db.FolderPermissions.Where(g => g.FolderId == query.FolderId).ToListAsync(cancellationToken);
        var directory = await users.FindByIdsAsync(grants.Select(g => g.UserId).Distinct().ToList(), cancellationToken);
        var byId = directory.ToDictionary(u => u.Id);

        // A grant whose user no longer exists has no one to show; the next "set permissions" removes it.
        return grants
            .Where(g => byId.ContainsKey(g.UserId))
            .Select(g => new FolderGrantEntry(g.UserId, byId[g.UserId].Email, byId[g.UserId].DisplayName, byId[g.UserId].Role, g.Access))
            .OrderBy(e => e.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public sealed class SetFolderPermissionsCommandHandler(IAppDbContext db, IUserDirectory users, IAuditTrail audit, ICurrentUser currentUser)
    : ICommandHandler<SetFolderPermissionsCommand>
{
    public async Task<Result> Handle(SetFolderPermissionsCommand command, CancellationToken cancellationToken)
    {
        if (!await db.Folders.AnyAsync(f => f.Id == command.FolderId, cancellationToken))
        {
            return Result.Failure(FolderErrors.NotFound);
        }

        var userIds = command.Grants.Select(g => g.UserId).Distinct().ToList();
        var known = userIds.Count == 0
            ? []
            : (await users.FindByIdsAsync(userIds, cancellationToken)).ToDictionary(u => u.Id);

        var unknown = userIds.Where(id => !known.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            return Result.Failure(FolderErrors.UnknownUsers(unknown));
        }

        var notAllowed = command.Grants
            .Where(g => !FolderAccessPolicy.CanBeGranted(known[g.UserId].Role, g.Access))
            .Select(g => g.UserId)
            .ToList();
        if (notAllowed.Count > 0)
        {
            return Result.Failure(FolderErrors.WriteNotAllowed(notAllowed));
        }

        var existing = await db.FolderPermissions.Where(g => g.FolderId == command.FolderId).ToListAsync(cancellationToken);
        var wanted = command.Grants.ToDictionary(g => g.UserId, g => g.Access);

        var removed = existing.Where(g => !wanted.ContainsKey(g.UserId)).ToList();
        var changed = existing.Where(g => wanted.TryGetValue(g.UserId, out var level) && level != g.Access).ToList();
        var added = command.Grants.Where(g => existing.All(e => e.UserId != g.UserId)).ToList();

        if (removed.Count + changed.Count + added.Count == 0)
        {
            return Result.Success();
        }

        var changeDetails =
            $"added={added.Count}[{string.Join(',', added.Select(g => $"{g.UserId}:{g.Access}"))}];" +
            $"changed={changed.Count}[{string.Join(',', changed.Select(g => $"{g.UserId}:{g.Access}>{wanted[g.UserId]}"))}];" +
            $"removed={removed.Count}[{string.Join(',', removed.Select(g => g.UserId))}]";

        foreach (var grant in removed)
        {
            db.FolderPermissions.Remove(grant);
        }

        foreach (var grant in changed)
        {
            grant.ChangeAccess(wanted[grant.UserId]);
        }

        foreach (var grant in added)
        {
            db.FolderPermissions.Add(FolderGrant.Grant(command.FolderId, grant.UserId, grant.Access));
        }

        audit.Record(new AuditEntry(
            AuditActions.FolderPermissionsChanged, AuditOutcome.Success, currentUser.UserId, "Folder", command.FolderId.ToString(), changeDetails));
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
