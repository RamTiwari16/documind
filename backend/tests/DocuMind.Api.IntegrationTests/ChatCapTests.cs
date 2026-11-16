using DocuMind.Api.Chats;
using DocuMind.Application.Chats;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

public sealed class ChatCapApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?> { ["Chats:MaxPerUser"] = "2" };
}

/// <summary>A signed-in user cannot fill the Chats table by looping POST /api/chats: at <c>Chats:MaxPerUser</c> the answer is a 409.</summary>
public class ChatCapTests(ChatCapApiFactory factory) : IClassFixture<ChatCapApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;
    private ApiClient Client => _world.Client;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<string> NewUserTokenAsync()
    {
        var password = TestSecrets.Password();
        var email = $"chat-cap-{Guid.NewGuid():N}@documind.test";
        await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password, email);
        return (await Client.LoginAsync(email, password)).AccessToken;
    }

    private Task<HttpResponseMessage> CreateChat(string token) => Client.PostAsync("/api/chats", new CreateChatRequest(null), token);

    [SqlServerFact]
    public async Task The_chat_after_the_limit_is_a_409_problem_and_nothing_is_deleted_to_make_room()
    {
        var token = await NewUserTokenAsync();
        var first = await ApiClient.ReadAsync<ChatSummary>(await CreateChat(token));
        var second = await ApiClient.ReadAsync<ChatSummary>(await CreateChat(token));

        var third = await CreateChat(token);

        third.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        third.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await ApiClient.ReadJsonAsync(third)).GetProperty("code").GetString().ShouldBe("Chat.LimitReached");
        var list = (await ApiClient.ReadAsync<PagedResultOf<ChatSummary>>(await Client.GetAsync("/api/chats?pageSize=200", token))).Items;
        list.Select(chat => chat.Id).ShouldBe([first.Id, second.Id], ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task Deleting_a_chat_makes_room_and_the_limit_is_per_user()
    {
        var busy = await NewUserTokenAsync();
        var other = await NewUserTokenAsync();
        var kept = await ApiClient.ReadAsync<ChatSummary>(await CreateChat(busy));
        await CreateChat(busy);
        (await CreateChat(busy)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await CreateChat(other)).StatusCode.ShouldBe(HttpStatusCode.Created); // somebody else is not affected
        (await Client.SendAsync(HttpMethod.Delete, $"/api/chats/{kept.Id}", null, busy)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await CreateChat(busy)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }
}
