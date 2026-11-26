using System.Text.Json;
using DocuMind.Api.Chats;
using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// What a turn does about tools over real HTTP, a real database and a scripted AI service (M6 plan N5, N6): <c>allowedTools</c> by the
/// caller's role, a context token per turn, the <c>tool</c> event validated and FORWARDED, the turn's own audit row, and a token that
/// is in no response, no log line and no audit row.
/// </summary>
public class ChatToolsTests(ChatApiFactory factory) : IClassFixture<ChatApiFactory>, IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly string[] FourTools = ["list_my_folders", "search_files", "get_document_info", "summarize_document"];

    private SeededWorld _world = null!;
    private ApiClient Client => _world.Client;
    private FakeAiChatClient Ai => factory.AiClient;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }

        Ai.Reset();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<Guid> CreateChatAsync(string token)
    {
        var response = await Client.PostAsync("/api/chats", new CreateChatRequest(null), token);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ApiClient.ReadAsync<ChatSummary>(response)).Id;
    }

    private string TokenOf(string who) => who switch { "viewer" => _world.Viewer.Token, "manager" => _world.Manager.Token, _ => _world.Admin.Token };

    private Guid UserOf(string who) => who switch { "viewer" => _world.Viewer.User.Id, "manager" => _world.Manager.User.Id, _ => _world.Admin.User.Id };

    private async Task<(Guid Chat, string Raw, List<SseEvent> Events)> AskAsync(string who, params AiChatEvent[] events)
    {
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(events.Length == 0 ? new AiChatEvent[] { FakeAiChatClient.Meta(), new AiTokenEvent("Hi."), FakeAiChatClient.Done() } : events);
        var chat = await CreateChatAsync(TokenOf(who));
        using var response = await Client.SendAsync(
            HttpMethod.Post, $"/api/chats/{chat}/messages", new SendMessageRequest("Which folders can I read?"), TokenOf(who), completion: HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var raw = await response.Content.ReadAsStringAsync();
        return (chat, raw, Sse.Parse(raw));
    }

    private async Task<AuditLogItem> TurnRowAsync(Guid chatId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var rows = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
                await Client.GetAsync("/api/admin/audit?pageSize=200&action=chat.", _world.Admin.Token))).Items;
            if (rows.SingleOrDefault(row => row.ResourceId == chatId.ToString()) is { } found)
            {
                return found;
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, "the turn's audit row never appeared");
            await Task.Delay(100);
        }
    }

    // --- allowedTools and the token ---------------------------------------------------------------------------------------------------

    [SqlServerTheory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task A_viewer_and_a_manager_turn_offers_the_four_tools_and_carries_a_token(string who)
    {
        await AskAsync(who);

        var request = Ai.Requests.Single();
        request.AllowedTools.ShouldBe(FourTools, ignoreOrder: true);
        request.ContextToken.ShouldNotBeNullOrWhiteSpace();
    }

    [SqlServerFact]
    public async Task An_admin_turn_offers_all_five_tools()
    {
        await AskAsync("admin");

        Ai.Requests.Single().AllowedTools.ShouldBe([.. FourTools, "get_audit_stats"], ignoreOrder: true);
    }

    [SqlServerTheory]
    [InlineData("viewer")]
    [InlineData("manager")]
    [InlineData("admin")]
    public async Task The_token_of_a_turn_is_valid_for_exactly_this_user_and_this_chat_for_at_most_two_minutes(string who)
    {
        var (chat, _, _) = await AskAsync(who);

        var claims = await factory.Services.GetRequiredService<IContextTokens>().ValidateAsync(Ai.Requests.Single().ContextToken, CancellationToken.None);

        claims.ShouldNotBeNull();
        claims.UserId.ShouldBe(UserOf(who));
        claims.ChatId.ShouldBe(chat);
        (claims.ExpiresAt - DateTimeOffset.UtcNow).ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(121));
    }

    [SqlServerFact]
    public async Task Every_turn_gets_a_fresh_token()
    {
        await AskAsync("viewer");
        var first = Ai.Requests.Single().ContextToken;
        await AskAsync("viewer");

        Ai.Requests.Single().ContextToken.ShouldNotBe(first);
    }

    // --- the tool event ---------------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Tool_events_reach_the_client_in_order_with_name_and_status_and_nothing_else()
    {
        var (_, _, events) = await AskAsync(
            "viewer", FakeAiChatClient.Meta(), new AiToolEvent("search_files", "running"), new AiToolEvent("search_files", "ok"),
            new AiTokenEvent("Found it."), FakeAiChatClient.Done());

        Sse.Names(events).ShouldBe("meta,tool,tool,token,done");
        var tools = events.Where(e => e.Name == "tool").ToList();
        tools[0].Data.EnumerateObject().Select(p => p.Name).ShouldBe(["name", "status"], ignoreOrder: true);
        tools.Select(e => (e.Data.GetProperty("name").GetString(), e.Data.GetProperty("status").GetString())).ShouldBe([("search_files", "running"), ("search_files", "ok")]);
    }

    [SqlServerFact]
    public async Task Tool_events_before_the_meta_event_reach_the_client_in_order_and_the_turn_row_has_both()
    {
        var (chat, _, events) = await AskAsync(
            "viewer", new AiToolEvent("search_files", "running"), new AiToolEvent("search_files", "ok"), FakeAiChatClient.Meta(),
            new AiTokenEvent("Found it."), FakeAiChatClient.Done());

        Sse.Names(events).ShouldBe("tool,tool,meta,token,done");
        var row = await TurnRowAsync(chat);
        row.Model.ShouldBe("fake-model");
        row.ToolCallsJson.ShouldNotBeNull().ShouldContain("search_files");
    }

    [SqlServerFact]
    public async Task Tool_events_with_a_bad_name_or_status_are_dropped_and_the_turn_is_not_harmed()
    {
        var (_, _, events) = await AskAsync(
            "viewer", FakeAiChatClient.Meta(), new AiToolEvent("Not A Tool!", "ok"), new AiToolEvent("search_files", "exploded"),
            new AiToolEvent("get_document_info", "denied"), new AiTokenEvent("Done."), FakeAiChatClient.Done());

        Sse.Names(events).ShouldBe("meta,tool,token,done");
        events.Single(e => e.Name == "tool").Data.GetProperty("name").GetString().ShouldBe("get_document_info");
    }

    [SqlServerFact]
    public async Task At_most_twelve_tool_events_reach_the_client_per_turn()
    {
        var tools = Enumerable.Range(0, 20).Select(i => (AiChatEvent)new AiToolEvent("search_files", i % 2 == 0 ? "running" : "ok")).ToArray();

        var (_, _, events) = await AskAsync("viewer", [FakeAiChatClient.Meta(), .. tools, new AiTokenEvent("Done."), FakeAiChatClient.Done()]);

        events.Count(e => e.Name == "tool").ShouldBe(12);
        events[^1].Name.ShouldBe("done");
    }

    // --- N5: the turn's row ----------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task The_turn_row_records_the_tool_events_it_saw_and_the_admin_audit_list_returns_them()
    {
        var (chat, _, _) = await AskAsync(
            "viewer", FakeAiChatClient.Meta(), new AiToolEvent("search_files", "running"), new AiToolEvent("search_files", "ok"),
            new AiToolEvent("get_document_info", "running"), new AiToolEvent("get_document_info", "denied"), new AiTokenEvent("Done."), FakeAiChatClient.Done());

        var row = await TurnRowAsync(chat);

        var entries = JsonDocument.Parse(row.ToolCallsJson!).RootElement.EnumerateArray()
            .Select(e => (e.GetProperty("tool").GetString(), e.GetProperty("status").GetString())).ToList();
        entries.ShouldBe([("search_files", "ok"), ("get_document_info", "denied")]);
    }

    [SqlServerFact]
    public async Task A_turn_without_tool_events_has_no_tool_calls_in_its_row()
    {
        var (chat, _, _) = await AskAsync("viewer");

        (await TurnRowAsync(chat)).ToolCallsJson.ShouldBeNull();
    }

    [SqlServerFact]
    public async Task The_context_token_is_in_no_response_no_audit_row_and_no_log_line()
    {
        var from = factory.Sink.Events.Count;

        var (chat, raw, _) = await AskAsync(
            "manager", FakeAiChatClient.Meta(), new AiToolEvent("list_my_folders", "running"), new AiToolEvent("list_my_folders", "ok"),
            new AiTokenEvent("Done."), FakeAiChatClient.Done());
        var token = Ai.Requests.Single().ContextToken!;

        var row = await TurnRowAsync(chat);
        raw.ShouldNotContain(token);
        JsonSerializer.Serialize(row, ApiClient.Json).ShouldNotContain(token);
        var messages = await Client.GetAsync($"/api/chats/{chat}/messages", _world.Manager.Token);
        (await messages.Content.ReadAsStringAsync()).ShouldNotContain(token);
        factory.Sink.Events.Skip(from)
            .Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture) + string.Concat(e.Properties.Values.Select(v => v.ToString())))
            .ShouldAllBe(line => !line.Contains(token, StringComparison.Ordinal));
    }

    [SqlServerFact]
    public async Task What_the_turn_sends_has_the_token_only_in_its_own_field()
    {
        await AskAsync("viewer");

        var request = Ai.Requests.Single();
        var token = request.ContextToken!;
        JsonSerializer.Serialize(request with { ContextToken = null }, Web).ShouldNotContain(token);
    }
}
