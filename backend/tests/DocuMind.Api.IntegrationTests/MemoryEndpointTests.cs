using System.Text.Json;
using DocuMind.Api.Chats;
using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Memories;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Acceptance criterion N1 over real HTTP and a real database: <c>GET /api/me/memories</c> returns only the caller's memories, oldest
/// first; <c>DELETE /api/me/memories/{id}</c> removes the caller's own and answers 404 for somebody else's and for an unknown id alike
/// (Admin included); the audit row holds the memory id and no text; there is no way to create a memory except through the chat.
/// Every test works with users created for it, so memory counts never leak from one test into another.
/// </summary>
public class MemoryEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private sealed record Caller(string Token, Guid UserId);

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

    // --- helpers ---------------------------------------------------------------------------------------------------------------

    private async Task<Caller> NewCallerAsync(Role role = Role.Viewer)
    {
        var password = TestSecrets.Password();
        var email = $"memory-{Guid.NewGuid():N}@documind.test";
        await Client.CreateUserAsync(_world.Admin.Token, role, password, email);
        var login = await Client.LoginAsync(email, password);
        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return new Caller(login.AccessToken, login.Body!.User.Id);
    }

    /// <summary>The caller asks the assistant to remember something: the AI service answers with a memory event (the one way to create one).</summary>
    private async Task RememberAsync(Caller caller, string text)
    {
        var chat = await ApiClient.ReadAsync<ChatSummary>(await Client.PostAsync("/api/chats", new CreateChatRequest(null), caller.Token));
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta(), new AiTokenEvent("Noted."), new AiMemoryEvent(text), FakeAiChatClient.Done());
        using var response = await Client.SendAsync(
            HttpMethod.Post, $"/api/chats/{chat.Id}/messages", new SendMessageRequest($"Remember that {text}"), caller.Token,
            completion: HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await Sse.ReadAllAsync(response);
        Ai.Reset();
    }

    private async Task<List<MemoryItem>> MemoriesOfAsync(Caller caller)
    {
        var response = await Client.GetAsync("/api/me/memories", caller.Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await ApiClient.ReadAsync<List<MemoryItem>>(response);
    }

    private Task<HttpResponseMessage> DeleteAsync(Guid id, string? token) =>
        Client.SendAsync(HttpMethod.Delete, $"/api/me/memories/{id}", null, token);

    private async Task<List<AuditLogItem>> AuditAsync(string actionPrefix) =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await Client.GetAsync($"/api/admin/audit?pageSize=200&action={actionPrefix}", _world.Admin.Token))).Items;

    // --- list ----------------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_user_without_memories_gets_an_empty_list()
    {
        var caller = await NewCallerAsync();

        var response = await Client.GetAsync("/api/me/memories", caller.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ApiClient.ReadJsonAsync(response)).GetArrayLength().ShouldBe(0);
    }

    [SqlServerFact]
    public async Task The_list_has_the_id_the_text_and_the_time_of_each_memory_oldest_first_and_nothing_else()
    {
        var caller = await NewCallerAsync();
        var first = Words.Unique("prefers short answers");
        var second = Words.Unique("always answer in tables");
        await RememberAsync(caller, first);
        await RememberAsync(caller, second);

        var response = await Client.GetAsync("/api/me/memories", caller.Token);
        var json = await ApiClient.ReadJsonAsync(response);

        json.GetArrayLength().ShouldBe(2);
        json[0].GetProperty("text").GetString().ShouldBe(first);
        json[1].GetProperty("text").GetString().ShouldBe(second);
        json[0].EnumerateObject().Select(p => p.Name).ShouldBe(["id", "text", "createdAt"], ignoreOrder: true);
        json[0].GetProperty("id").GetGuid().ShouldNotBe(Guid.Empty);
        json[0].GetProperty("createdAt").GetDateTimeOffset().ShouldBeLessThanOrEqualTo(json[1].GetProperty("createdAt").GetDateTimeOffset());
    }

    [SqlServerFact]
    public async Task Each_user_sees_only_their_own_memories_and_an_Admin_sees_only_their_own_too()
    {
        var viewer = await NewCallerAsync(Role.Viewer);
        var manager = await NewCallerAsync(Role.Manager);
        var admin = await NewCallerAsync(Role.Admin);
        var viewersText = Words.Unique("viewer prefers tables");
        var managersText = Words.Unique("manager prefers bullets");
        await RememberAsync(viewer, viewersText);
        await RememberAsync(manager, managersText);

        (await MemoriesOfAsync(viewer)).Select(m => m.Text).ShouldBe([viewersText]);
        (await MemoriesOfAsync(manager)).Select(m => m.Text).ShouldBe([managersText]);
        (await MemoriesOfAsync(admin)).ShouldBeEmpty();
        (await ApiClient.ReadJsonAsync(await Client.GetAsync("/api/me/memories", _world.Admin.Token))).GetRawText().ShouldNotContain(viewersText);
    }

    [SqlServerTheory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Manager)]
    [InlineData(Role.Admin)]
    public async Task Every_signed_in_role_lists_and_deletes_their_own_memory(Role role)
    {
        var caller = await NewCallerAsync(role);
        await RememberAsync(caller, Words.Unique("prefers short answers"));
        var memory = (await MemoriesOfAsync(caller)).Single();

        (await DeleteAsync(memory.Id, caller.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await MemoriesOfAsync(caller)).ShouldBeEmpty();
    }

    // --- delete --------------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Deleting_a_memory_removes_it_for_good_leaves_the_others_and_audits_it_without_the_text()
    {
        var caller = await NewCallerAsync();
        var doomed = Words.Unique("doomed preference");
        var kept = Words.Unique("kept preference");
        await RememberAsync(caller, doomed);
        await RememberAsync(caller, kept);
        var memories = await MemoriesOfAsync(caller);
        var id = memories.Single(m => m.Text == doomed).Id;

        var deleted = await DeleteAsync(id, caller.Token);

        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MemoriesOfAsync(caller)).Select(m => m.Text).ShouldBe([kept]);
        var row = (await AuditAsync("memory.deleted")).Single(r => r.Details == $"memory={id}");
        row.UserId.ShouldBe(caller.UserId);
        row.Outcome.ShouldBe(AuditOutcome.Success);
        JsonSerializer.Serialize(await AuditAsync(string.Empty), ApiClient.Json).ShouldNotContain(doomed); // no audit row holds the text
    }

    [SqlServerFact]
    public async Task Deleting_the_same_memory_twice_is_a_404_the_second_time()
    {
        var caller = await NewCallerAsync();
        await RememberAsync(caller, Words.Unique("prefers short answers"));
        var id = (await MemoriesOfAsync(caller)).Single().Id;

        (await DeleteAsync(id, caller.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await DeleteAsync(id, caller.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerFact]
    public async Task Somebody_elses_memory_is_a_404_for_everybody_Admin_included_and_stays_untouched()
    {
        var owner = await NewCallerAsync();
        var text = Words.Unique("prefers short answers");
        await RememberAsync(owner, text);
        var id = (await MemoriesOfAsync(owner)).Single().Id;
        var other = await NewCallerAsync(Role.Viewer);

        foreach (var intruder in new[] { _world.Manager.Token, _world.Admin.Token, other.Token })
        {
            (await DeleteAsync(id, intruder)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        (await MemoriesOfAsync(owner)).Select(m => m.Text).ShouldBe([text]); // untouched
        (await AuditAsync("memory.deleted")).ShouldNotContain(r => r.Details == $"memory={id}");
    }

    [SqlServerFact]
    public async Task An_unknown_memory_is_the_same_404_as_somebody_elses_and_a_malformed_id_is_a_404_too()
    {
        var owner = await NewCallerAsync();
        await RememberAsync(owner, Words.Unique("prefers short answers"));
        var theirs = (await MemoriesOfAsync(owner)).Single().Id;
        var caller = await NewCallerAsync();

        var unknown = await DeleteAsync(Guid.NewGuid(), caller.Token);
        var others = await DeleteAsync(theirs, caller.Token);

        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        others.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var a = await ApiClient.ReadJsonAsync(unknown);
        var b = await ApiClient.ReadJsonAsync(others);
        b.GetProperty("code").GetString().ShouldBe(a.GetProperty("code").GetString());
        b.GetProperty("detail").GetString().ShouldBe(a.GetProperty("detail").GetString());
        (await Client.SendAsync(HttpMethod.Delete, "/api/me/memories/not-a-guid", null, caller.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // --- 401 and "no POST" ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Without_a_token_both_endpoints_answer_401()
    {
        (await Client.GetAsync("/api/me/memories")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await DeleteAsync(Guid.NewGuid(), token: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_memory_cannot_be_created_through_the_REST_api_only_through_the_chat()
    {
        var caller = await NewCallerAsync();

        var created = await Client.PostAsync("/api/me/memories", new { text = "Prefers short answers" }, caller.Token);

        created.IsSuccessStatusCode.ShouldBeFalse();
        (await MemoriesOfAsync(caller)).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task A_memory_cannot_be_changed_through_the_REST_api_either()
    {
        var caller = await NewCallerAsync();
        await RememberAsync(caller, Words.Unique("prefers short answers"));
        var memory = (await MemoriesOfAsync(caller)).Single();

        var changed = await Client.PutAsync($"/api/me/memories/{memory.Id}", new { text = "Something else" }, caller.Token);

        changed.IsSuccessStatusCode.ShouldBeFalse();
        (await MemoriesOfAsync(caller)).Single().Text.ShouldBe(memory.Text);
    }
}
