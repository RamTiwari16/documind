using System.Data;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;
using DocuMind.Domain.Folders;
using DocuMind.Domain.Identity;
using DocuMind.Domain.Memories;
using DocuMind.Domain.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DocuMind.Application.Abstractions;

/// <summary>Time source, so tests control "now".</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>The caller of the current request. Built from the validated access token, never from request input.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    Guid? UserId { get; }

    Role? Role { get; }
}

public interface ICorrelationContext
{
    string? CorrelationId { get; }
}

/// <summary>
/// The unit of work over the module-owned tables (spec 4.2: EF Core through IAppDbContext, no generic repository).
/// Identity-managed data (users, passwords, roles) is deliberately absent: it sits behind <c>IUserAccountService</c>.
/// </summary>
public interface IAppDbContext
{
    DbSet<RefreshToken> RefreshTokens { get; }

    DbSet<Folder> Folders { get; }

    DbSet<FolderGrant> FolderPermissions { get; }

    DbSet<AuditLog> AuditLogs { get; }

    DbSet<Document> Documents { get; }

    DbSet<OutboxMessage> OutboxMessages { get; }

    DbSet<Chat> Chats { get; }

    DbSet<ChatMessage> ChatMessages { get; }

    DbSet<UserMemory> UserMemories { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken);

    Task<IDbContextTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken);

    /// <summary>
    /// Forgets every loaded and staged entity. Used before retrying a unit of work that lost an optimistic-concurrency race:
    /// the retry must start from what is in the database now, not from stale tracked copies.
    /// </summary>
    void ClearChangeTracker();
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public static class Paging
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    /// <summary>Keeps <c>(page - 1) * pageSize</c> far below int.MaxValue.</summary>
    public const int MaxPage = 1_000_000;
}
