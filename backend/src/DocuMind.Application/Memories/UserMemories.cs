using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Memories;
using DocuMind.Domain.Memories;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Memories;

/// <summary>
/// The Memories module as the chat uses it (<see cref="IUserMemories"/>). Reading starts from one user's rows; staging applies every
/// memory rule once more (the AI service is trusted, not blindly) and only ADDS to the unit of work.
/// </summary>
public sealed class UserMemories(IAppDbContext db, IClock clock) : IUserMemories
{
    /// <summary>
    /// At most <see cref="MemoryRules.MaxPerUser"/> (the oldest 20) are used: they are what goes into the prompt. Staging is check-then-add
    /// without a lock, so two simultaneous turns of one user can both pass the limit and a race can exceed it by one; the extra row is
    /// not used until the user deletes one, and <c>GET /api/me/memories</c> lists every row so they can.
    /// </summary>
    public async Task<IReadOnlyList<UserMemoryInfo>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.UserMemories
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Take(MemoryRules.MaxPerUser)
            .Select(m => new UserMemoryInfo(m.Id, m.Text))
            .ToListAsync(cancellationToken);

    public async Task<MemoryStageResult> StageAsync(Guid userId, string text, CancellationToken cancellationToken)
    {
        var created = UserMemory.Create(userId, text, clock.UtcNow);
        if (created.IsFailure)
        {
            return MemoryStageResult.Rejected;
        }

        // At most 20 short texts of this one user: compared here, in memory, so "Short answers" and "short answers" are the same
        // memory whatever the database collation is.
        var existing = await db.UserMemories
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .Select(m => m.Text)
            .ToListAsync(cancellationToken);

        if (existing.Exists(known => string.Equals(known.Trim(), created.Value.Text, StringComparison.OrdinalIgnoreCase)))
        {
            return MemoryStageResult.Duplicate;
        }

        // Not atomic with the save below (accepted): a race between two turns can leave 21 rows, never more than one extra.
        if (existing.Count >= MemoryRules.MaxPerUser)
        {
            return MemoryStageResult.LimitReached;
        }

        db.UserMemories.Add(created.Value);
        return MemoryStageResult.Saved;
    }
}
