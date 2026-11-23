using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Memories;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Memories;

/// <summary>
/// The query starts from the caller's own memories, so another user's memory can never be in the list (an Admin's included). It lists
/// EVERY row, not only the 20 the assistant uses: a race between two turns can leave one extra, and the user must be able to delete it.
/// </summary>
public sealed class ListMyMemoriesQueryHandler(ICurrentUser currentUser, IAppDbContext db)
    : IQueryHandler<ListMyMemoriesQuery, IReadOnlyList<MemoryItem>>
{
    public async Task<Result<IReadOnlyList<MemoryItem>>> Handle(ListMyMemoriesQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure<IReadOnlyList<MemoryItem>>(CommonErrors.NotSignedIn);
        }

        IReadOnlyList<MemoryItem> items = await db.UserMemories
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Select(m => new MemoryItem(m.Id, m.Text, m.CreatedAt))
            .ToListAsync(cancellationToken);
        return Result.Success(items);
    }
}

/// <summary>
/// Removes one of the caller's memories and audits it with the memory's id only (the text may be personal: ADR-012). Somebody else's
/// memory and an unknown id get the same answer, so the endpoint cannot be used to find out which ids exist.
/// </summary>
public sealed class DeleteMyMemoryCommandHandler(ICurrentUser currentUser, IAppDbContext db, IAuditTrail audit)
    : ICommandHandler<DeleteMyMemoryCommand>
{
    public async Task<Result> Handle(DeleteMyMemoryCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure(CommonErrors.NotSignedIn);
        }

        var memory = await db.UserMemories.FirstOrDefaultAsync(m => m.Id == command.MemoryId && m.UserId == userId, cancellationToken);
        if (memory is null)
        {
            return Result.Failure(MemoryErrors.NotFound);
        }

        db.UserMemories.Remove(memory);
        audit.Record(new AuditEntry(
            AuditActions.MemoryDeleted, AuditOutcome.Success, userId, "Memory", memory.Id.ToString(), $"memory={memory.Id}"));
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
