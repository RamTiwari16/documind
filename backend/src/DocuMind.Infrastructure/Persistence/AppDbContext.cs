using System.Data;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Documents;
using DocuMind.Domain.Folders;
using DocuMind.Domain.Identity;
using DocuMind.Domain.Memories;
using DocuMind.Domain.Outbox;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// One database context, one EF configuration class per module entity (picked up by assembly scanning).
/// Application sees it only as <see cref="IAppDbContext"/>, which hides the Identity tables.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options), IAppDbContext
{
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Folder> Folders => Set<Folder>();

    public DbSet<FolderGrant> FolderPermissions => Set<FolderGrant>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<Document> Documents => Set<Document>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<Chat> Chats => Set<Chat>();

    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    public DbSet<UserMemory> UserMemories => Set<UserMemory>();

    public Task<IDbContextTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken) =>
        Database.BeginTransactionAsync(isolationLevel, cancellationToken);

    public void ClearChangeTracker() => ChangeTracker.Clear();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
