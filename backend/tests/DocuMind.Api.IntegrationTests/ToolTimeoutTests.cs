using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocuMind.Api.IntegrationTests;

/// <summary>A document search that never finishes unless it is cancelled (a stuck database, a lock), to prove what the tool endpoint does about it.</summary>
internal sealed class StuckDocuments : IReadableDocuments
{
    public async Task<DocumentSearchPage> SearchAsync(Guid userId, Role role, string nameQuery, Guid? folderId, int max, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new DocumentSearchPage([], 0);
    }

    public Task<ReadableDocument?> FindAsync(Guid userId, Role role, Guid documentId, CancellationToken cancellationToken) =>
        Task.FromResult<ReadableDocument?>(null);
}

/// <summary>
/// A document search that is stuck INSIDE the database, on the very context the request's audit row is saved on (the real shape of a slow
/// tool: a cancelled query is still unwinding on the context when the limit fires). M6 review round 2.
/// </summary>
internal sealed class StuckInDatabaseDocuments(AppDbContext db) : IReadableDocuments
{
    public async Task<DocumentSearchPage> SearchAsync(Guid userId, Role role, string nameQuery, Guid? folderId, int max, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync("WAITFOR DELAY '00:00:30'", cancellationToken);
        return new DocumentSearchPage([], 0);
    }

    public Task<ReadableDocument?> FindAsync(Guid userId, Role role, Guid documentId, CancellationToken cancellationToken) =>
        Task.FromResult<ReadableDocument?>(null);
}

/// <summary>The app with a 1 second tool limit and a document search stuck in a real database command.</summary>
public sealed class StuckInDatabaseToolApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings { get; } =
        new Dictionary<string, string?> { ["Tools:ToolTimeoutSeconds"] = "1" };

    protected override void ConfigureExtraServices(IServiceCollection services)
    {
        services.RemoveAll<IReadableDocuments>();
        services.AddScoped<IReadableDocuments, StuckInDatabaseDocuments>();
    }
}

/// <summary>The app with a 1 second tool limit and a document search that never finishes.</summary>
public sealed class StuckToolApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings { get; } =
        new Dictionary<string, string?> { ["Tools:ToolTimeoutSeconds"] = "1" };

    protected override void ConfigureExtraServices(IServiceCollection services)
    {
        services.RemoveAll<IReadableDocuments>();
        services.AddScoped<IReadableDocuments, StuckDocuments>();
    }
}

/// <summary>M6 review: a tool slower than the limit is a 504 with exactly one <c>tool.failed</c> audit row, and a caller that gives up still leaves its row.</summary>
public class ToolTimeoutTests(StuckToolApiFactory factory) : IClassFixture<StuckToolApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<(Guid Chat, string Token)> NewChatAndTokenAsync()
    {
        var created = await _world.Client.PostAsync("/api/chats", new DocuMind.Api.Chats.CreateChatRequest(null), _world.Viewer.Token);
        var chat = (await ApiClient.ReadAsync<ChatSummary>(created)).Id;
        return (chat, factory.Services.GetRequiredService<IContextTokens>().Issue(_world.Viewer.User.Id, chat).Value);
    }

    private Task<HttpResponseMessage> SearchAsync(string token, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/internal/tools/search_files")
        {
            Content = JsonContent.Create(new { arguments = new { nameQuery = "anything" } }),
        };
        request.Headers.Add("X-Internal-Api-Key", factory.InternalApiKey);
        request.Headers.Add("X-Context-Token", token);
        return _world.Client.Http.SendAsync(request, cancellationToken);
    }

    private async Task<List<AuditLogItem>> ToolRowsAsync(Guid chat) =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await _world.Client.GetAsync("/api/admin/audit?pageSize=200&action=tool.", _world.Admin.Token))).Items
        .Where(row => row.ResourceId == chat.ToString()).ToList();

    [SqlServerFact]
    public async Task A_tool_slower_than_the_limit_is_a_504_and_leaves_exactly_one_failed_row()
    {
        var (chat, token) = await NewChatAndTokenAsync();

        using var response = await SearchAsync(token);

        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("tool_timeout");
        var row = (await ToolRowsAsync(chat)).ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.failed");
        row.Outcome.ShouldBe(Domain.Contracts.Audit.AuditOutcome.Failure);
        row.Details.ShouldBe("tool=search_files;error=tool_timeout");
    }

    [SqlServerFact]
    public async Task A_caller_that_drops_the_connection_before_the_limit_still_leaves_exactly_one_failed_row()
    {
        var (chat, token) = await NewChatAndTokenAsync();
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Should.ThrowAsync<OperationCanceledException>(() => SearchAsync(token, giveUp.Token));

        var deadline = DateTime.UtcNow.AddSeconds(15);
        List<AuditLogItem> rows;
        do
        {
            await Task.Delay(100);
            rows = await ToolRowsAsync(chat);
        }
        while (rows.Count == 0 && DateTime.UtcNow < deadline);

        var row = rows.ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.failed");
        row.Details.ShouldBe("tool=search_files;error=caller_aborted");
    }
}

/// <summary>
/// M6 review round 2: the same two cases with a tool that is stuck in a REAL database command on the request's own context. Before the fix
/// the audit save ran while the cancelled command was still unwinding, threw "a second operation was started on this context", and the call
/// answered 500 with no row.
/// </summary>
public class ToolTimeoutInDatabaseTests(StuckInDatabaseToolApiFactory factory) : IClassFixture<StuckInDatabaseToolApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<(Guid Chat, string Token)> NewChatAndTokenAsync()
    {
        var created = await _world.Client.PostAsync("/api/chats", new DocuMind.Api.Chats.CreateChatRequest(null), _world.Viewer.Token);
        var chat = (await ApiClient.ReadAsync<ChatSummary>(created)).Id;
        return (chat, factory.Services.GetRequiredService<IContextTokens>().Issue(_world.Viewer.User.Id, chat).Value);
    }

    private Task<HttpResponseMessage> SearchAsync(string token, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/internal/tools/search_files")
        {
            Content = JsonContent.Create(new { arguments = new { nameQuery = "anything" } }),
        };
        request.Headers.Add("X-Internal-Api-Key", factory.InternalApiKey);
        request.Headers.Add("X-Context-Token", token);
        return _world.Client.Http.SendAsync(request, cancellationToken);
    }

    private async Task<List<AuditLogItem>> ToolRowsAsync(Guid chat) =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await _world.Client.GetAsync("/api/admin/audit?pageSize=200&action=tool.", _world.Admin.Token))).Items
        .Where(row => row.ResourceId == chat.ToString()).ToList();

    [SqlServerFact]
    public async Task A_tool_stuck_in_a_database_command_is_a_504_and_leaves_exactly_one_failed_row()
    {
        var (chat, token) = await NewChatAndTokenAsync();

        using var response = await SearchAsync(token);

        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("tool_timeout");
        var row = (await ToolRowsAsync(chat)).ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.failed");
        row.Details.ShouldBe("tool=search_files;error=tool_timeout");
    }

    [SqlServerFact]
    public async Task A_caller_that_gives_up_on_a_tool_stuck_in_a_database_command_still_leaves_exactly_one_failed_row()
    {
        var (chat, token) = await NewChatAndTokenAsync();
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Should.ThrowAsync<OperationCanceledException>(() => SearchAsync(token, giveUp.Token));

        var deadline = DateTime.UtcNow.AddSeconds(15);
        List<AuditLogItem> rows;
        do
        {
            await Task.Delay(100);
            rows = await ToolRowsAsync(chat);
        }
        while (rows.Count == 0 && DateTime.UtcNow < deadline);

        var row = rows.ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.failed");
        row.Details.ShouldBe("tool=search_files;error=caller_aborted");
    }
}
