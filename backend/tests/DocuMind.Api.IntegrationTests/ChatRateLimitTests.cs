using DocuMind.Api.Chats;
using DocuMind.Application.Chats;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

public sealed class ChatLimitsApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["RateLimiting:ChatPerMinute"] = "8",
        ["RateLimiting:ChatConcurrentPerUser"] = "1",
    };
}

/// <summary>
/// Acceptance criterion C15 (spec 7): chat messages are limited per signed-in user per minute AND by the number of answers streaming
/// to one user at once. Each test uses fresh users, because the limits are keyed on the token's sub and shared by the whole class.
/// </summary>
public class ChatRateLimitTests(ChatLimitsApiFactory factory) : IClassFixture<ChatLimitsApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;
    private ApiClient Client => _world.Client;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }

        factory.AiClient.Reset();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Caller(string Token, Guid UserId, Guid ChatId);

    private async Task<Caller> NewCallerAsync()
    {
        var password = TestSecrets.Password();
        var email = $"chat-limit-{Guid.NewGuid():N}@documind.test";
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password, email);
        var session = await Client.LoginAsync(email, password);
        var created = await Client.PostAsync("/api/chats", new CreateChatRequest(null), session.AccessToken);
        return new Caller(session.AccessToken, user.Id, (await ApiClient.ReadAsync<ChatSummary>(created)).Id);
    }

    private Task<HttpResponseMessage> Ask(Caller caller, Guid? chat = null) =>
        Client.SendAsync(
            HttpMethod.Post, $"/api/chats/{chat ?? caller.ChatId}/messages", new SendMessageRequest("What is the notice period?"), caller.Token,
            completion: HttpCompletionOption.ResponseHeadersRead);

    [SqlServerFact]
    public async Task The_ninth_message_in_a_minute_is_a_429_with_retry_after_before_anything_is_saved_or_sent()
    {
        var caller = await NewCallerAsync();
        for (var i = 0; i < 8; i++)
        {
            using var ok = await Ask(caller);
            ok.StatusCode.ShouldBe(HttpStatusCode.OK);
            await Sse.ReadAllAsync(ok);
        }

        using var limited = await Ask(caller);

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.ShouldNotBeNull();
        limited.Headers.RetryAfter.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 60);
        limited.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await ApiClient.ReadJsonAsync(limited)).GetProperty("code").GetString().ShouldBe("RateLimit.Exceeded");
        factory.AiClient.Requests.Count.ShouldBe(8); // the AI service was not called for the refused message
        var messages = await Client.GetAsync($"/api/chats/{caller.ChatId}/messages", caller.Token);
        (await ApiClient.ReadAsync<PagedResultOf<ChatMessageItem>>(messages)).TotalCount.ShouldBe(16); // 8 questions and 8 answers: the ninth was not saved
    }

    [SqlServerFact]
    public async Task The_limit_is_per_user_so_somebody_else_is_not_affected()
    {
        var busy = await NewCallerAsync();
        var other = await NewCallerAsync();
        for (var i = 0; i < 8; i++)
        {
            using var ok = await Ask(busy);
            await Sse.ReadAllAsync(ok);
        }

        using var limited = await Ask(busy);
        using var unaffected = await Ask(other);

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        unaffected.StatusCode.ShouldBe(HttpStatusCode.OK);
        await Sse.ReadAllAsync(unaffected);
    }

    [SqlServerFact]
    public async Task Other_chat_calls_are_not_counted_against_the_message_limit()
    {
        var caller = await NewCallerAsync();

        for (var i = 0; i < 10; i++)
        {
            (await Client.GetAsync("/api/chats", caller.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await Client.GetAsync($"/api/chats/{caller.ChatId}/messages", caller.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var ask = await Ask(caller);
        ask.StatusCode.ShouldBe(HttpStatusCode.OK);
        await Sse.ReadAllAsync(ask);
    }

    [SqlServerFact]
    public async Task A_second_answer_streaming_to_the_same_user_at_once_is_a_429_and_other_users_are_not_affected()
    {
        var streaming = await NewCallerAsync();
        var second = await Client.PostAsync("/api/chats", new CreateChatRequest(null), streaming.Token);
        var secondChat = (await ApiClient.ReadAsync<ChatSummary>(second)).Id;
        var other = await NewCallerAsync();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only the first user's answer is held open; everybody else's finishes at once.
        factory.AiClient.Script = (request, token) => request.User.Id == streaming.UserId
            ? FakeAiChatClient.EventsThenWait(sent, release.Task, [FakeAiChatClient.Meta(), new AiTokenEvent("slow")], [FakeAiChatClient.Done()], token)
            : FakeAiChatClient.DefaultScript(request, token);

        using var first = await Ask(streaming);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using var tooMany = await Ask(streaming, secondChat);
        using var unaffected = await Ask(other);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        tooMany.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await ApiClient.ReadJsonAsync(tooMany)).GetProperty("code").GetString().ShouldBe("RateLimit.Exceeded");
        unaffected.StatusCode.ShouldBe(HttpStatusCode.OK);
        await Sse.ReadAllAsync(unaffected);

        // Once the first answer is complete the slot is free again.
        release.SetResult();
        Sse.Names(await Sse.ReadAllAsync(first)).ShouldBe("meta,token,done");
        factory.AiClient.Script = FakeAiChatClient.DefaultScript;
        using var after = await WaitForSlotAsync(streaming, secondChat);
        after.StatusCode.ShouldBe(HttpStatusCode.OK);
        await Sse.ReadAllAsync(after);
    }

    [SqlServerFact]
    public async Task Requests_turned_away_because_an_answer_is_still_streaming_do_not_use_up_the_per_minute_allowance()
    {
        var caller = await NewCallerAsync();
        var second = await Client.PostAsync("/api/chats", new CreateChatRequest(null), caller.Token);
        var secondChat = (await ApiClient.ReadAsync<ChatSummary>(second)).Id;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.AiClient.Script = (_, token) =>
            FakeAiChatClient.EventsThenWait(sent, release.Task, [FakeAiChatClient.Meta(), new AiTokenEvent("slow")], [FakeAiChatClient.Done()], token);

        using var first = await Ask(caller);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        for (var i = 0; i < 12; i++)
        {
            // More than the eight a minute: if these used permits, the loop below could not get its seven.
            using var refused = await Ask(caller, secondChat);
            refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        }

        release.SetResult();
        await Sse.ReadAllAsync(first);
        factory.AiClient.Script = FakeAiChatClient.DefaultScript;

        for (var i = 0; i < 7; i++)
        {
            using var ok = await WaitForSlotAsync(caller, secondChat);
            ok.StatusCode.ShouldBe(HttpStatusCode.OK);
            await Sse.ReadAllAsync(ok);
        }
    }

    /// <summary>The lease is released when the request ends, which can be just after the client read the last byte: give it a moment.</summary>
    private async Task<HttpResponseMessage> WaitForSlotAsync(Caller caller, Guid chat)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var response = await Ask(caller, chat);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(50);
        }

        throw new TimeoutException("The stream slot was never released.");
    }
}
