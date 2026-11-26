using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Domain.Contracts.Identity;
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
