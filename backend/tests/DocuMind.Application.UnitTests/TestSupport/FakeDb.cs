using System.Data;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Documents;
using DocuMind.Domain.Folders;
using DocuMind.Domain.Identity;
using DocuMind.Domain.Memories;
using DocuMind.Domain.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MockQueryable.NSubstitute;

namespace DocuMind.Application.UnitTests.TestSupport;

/// <summary>
/// An <see cref="IAppDbContext"/> backed by plain lists: async LINQ works (MockQueryable), Add/Remove change the lists,
/// and nothing touches a database. Tests assert on the lists and on <see cref="SaveCalls"/>.
/// </summary>
internal sealed class FakeDb
{
    public FakeDb()
    {
        Context = Substitute.For<IAppDbContext>();

        // Build every set BEFORE configuring the context: creating a substitute between "Context.X" and ".Returns(...)"
        // makes NSubstitute lose track of which call is being configured.
        var refreshTokens = Set(RefreshTokens);
        var folders = Set(Folders);
        var grants = Set(Grants);
        var auditLogs = Set(AuditLogs);
        var documents = Set(Documents);
        var outbox = Set(OutboxMessages);
        var chats = Set(Chats);
        var chatMessages = Set(ChatMessages);
        var userMemories = Set(UserMemories);
        Context.RefreshTokens.Returns(refreshTokens);
        Context.Folders.Returns(folders);
        Context.FolderPermissions.Returns(grants);
        Context.AuditLogs.Returns(auditLogs);
        Context.Documents.Returns(documents);
        Context.OutboxMessages.Returns(outbox);
        Context.Chats.Returns(chats);
        Context.ChatMessages.Returns(chatMessages);
        Context.UserMemories.Returns(userMemories);

        Context.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            SaveCalls++;
            if (SaveFailuresOnce.Count > 0)
            {
                return Task.FromException<int>(SaveFailuresOnce.Dequeue());
            }

            return SaveException is null ? Task.FromResult(1) : Task.FromException<int>(SaveException);
        });

        Context.When(c => c.ClearChangeTracker()).Do(_ =>
        {
            ClearTrackerCalls++;
            OnClearTracker?.Invoke();
        });

        Context.BeginTransactionAsync(Arg.Any<IsolationLevel>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var transaction = Substitute.For<IDbContextTransaction>();
            Transactions.Add(transaction);
            Isolation.Add(call.Arg<IsolationLevel>());
            return Task.FromResult(transaction);
        });
    }

    public IAppDbContext Context { get; }

    public List<RefreshToken> RefreshTokens { get; } = [];

    public List<Folder> Folders { get; } = [];

    public List<FolderGrant> Grants { get; } = [];

    public List<AuditLog> AuditLogs { get; } = [];

    public List<Document> Documents { get; } = [];

    public List<OutboxMessage> OutboxMessages { get; } = [];

    public List<Chat> Chats { get; } = [];

    public List<ChatMessage> ChatMessages { get; } = [];

    public List<UserMemory> UserMemories { get; } = [];

    public List<IDbContextTransaction> Transactions { get; } = [];

    public List<IsolationLevel> Isolation { get; } = [];

    public int SaveCalls { get; private set; }

    /// <summary>When set, SaveChangesAsync fails with it (to test conflict and failure paths).</summary>
    public Exception? SaveException { get; set; }

    /// <summary>Failures for the next SaveChangesAsync calls only (then saves succeed): a lost race that a retry can win.</summary>
    public Queue<Exception> SaveFailuresOnce { get; } = new();

    public int ClearTrackerCalls { get; private set; }

    /// <summary>
    /// A real ChangeTracker.Clear() drops the handler's in-memory changes and the next query reads what the database holds now
    /// (including what the competing request committed). Tests set this to replace the lists with that "database truth".
    /// </summary>
    public Action? OnClearTracker { get; set; }

    public bool TransactionWasCommitted =>
        Transactions.Count > 0 && Transactions.All(t => t.ReceivedCalls().Any(c => c.GetMethodInfo().Name == "CommitAsync"));

    private static DbSet<T> Set<T>(List<T> list)
        where T : class
    {
        var set = list.BuildMockDbSet();
        set.When(s => s.Add(Arg.Any<T>())).Do(call => list.Add(call.Arg<T>()));
        set.When(s => s.Remove(Arg.Any<T>())).Do(call => list.Remove(call.Arg<T>()));
        return set;
    }
}
