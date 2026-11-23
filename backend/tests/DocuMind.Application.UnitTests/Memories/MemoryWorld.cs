using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Memories;
using DocuMind.Application.Memories;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Memories;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Memories;

/// <summary>
/// The set-up of the memory tests: lists for a database, a signed-in user, and the two use cases resolved the way production resolves
/// them (from <c>AddApplication()</c>, behind the authorization and validation guard), so the tests need neither the handlers' class
/// names nor the order of their constructor parameters.
/// </summary>
internal sealed class MemoryWorld
{
    public MemoryWorld(Role role = Role.Viewer)
    {
        CurrentUser = TestCurrentUser.As(role, UserId);
    }

    public FakeDb Db { get; } = new();

    public FakeClock Clock { get; } = FakeClock.At2026();

    public RecordingAuditTrail Audit { get; } = new();

    public Guid UserId { get; } = Guid.NewGuid();

    public TestCurrentUser CurrentUser { get; }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(CurrentUser);
        services.AddSingleton(Db.Context);
        services.AddSingleton<IClock>(Clock);
        services.AddSingleton<IAuditTrail>(Audit);
        services.AddApplication();
        return services.BuildServiceProvider();
    }

    /// <summary>The contract the chat uses, built over the same lists (the way the host would register it).</summary>
    public UserMemories Service()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Db.Context);
        services.AddSingleton<IClock>(Clock);
        return ActivatorUtilities.CreateInstance<UserMemories>(services.BuildServiceProvider());
    }

    public async Task<Result<IReadOnlyList<MemoryItem>>> List()
    {
        await using var provider = Build();
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IQueryHandler<ListMyMemoriesQuery, IReadOnlyList<MemoryItem>>>()
            .Handle(new ListMyMemoriesQuery(), CancellationToken.None);
    }

    public async Task<Result> Delete(Guid memoryId)
    {
        await using var provider = Build();
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<DeleteMyMemoryCommand>>()
            .Handle(new DeleteMyMemoryCommand(memoryId), CancellationToken.None);
    }

    /// <summary>Stores a memory directly (no limit, no duplicate check), <paramref name="minutesAgo"/> minutes before "now".</summary>
    public UserMemory Add(string text, Guid? owner = null, int minutesAgo = 0)
    {
        var memory = MemorySeed.Make(owner ?? UserId, text, Clock.UtcNow.AddMinutes(-minutesAgo));
        Db.UserMemories.Add(memory);
        return memory;
    }
}
