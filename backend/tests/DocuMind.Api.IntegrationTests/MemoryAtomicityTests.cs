using DocuMind.Api.Chats;
using DocuMind.Application.Chats;
using DocuMind.Application.Memories;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.Data.SqlClient;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Acceptance criteria N3 and N4: a memory and a summary are saved in the SAME unit of work as the assistant message and the audit row
/// of the turn. A trigger that rejects the turn's audit row forces exactly the failure the unit of work must survive: nothing of the
/// turn may persist (the same technique as <see cref="AuditAtomicityTests"/>).
/// </summary>
public class MemoryAtomicityTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string TriggerName = "trg_test_block_answered_turn_audit";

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

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(factory.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> NewUserTokenAsync()
    {
        var password = TestSecrets.Password();
        var email = $"atomic-{Guid.NewGuid():N}@documind.test";
        await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password, email);
        return (await Client.LoginAsync(email, password)).AccessToken;
    }

    private async Task<HttpResponseMessage> StartAskAsync(Guid chat, string token, string question, params AiChatEvent[] script)
    {
        Ai.Reset();
        if (script.Length > 0)
        {
            Ai.Script = (_, _) => FakeAiChatClient.Events(script);
        }

        return await Client.SendAsync(
            HttpMethod.Post, $"/api/chats/{chat}/messages", new SendMessageRequest(question), token, completion: HttpCompletionOption.ResponseHeadersRead);
    }

    /// <summary>Asks <paramref name="turns"/> questions with the default answer and reads each stream to its end.</summary>
    private async Task FillAsync(Guid chat, string token, int turns)
    {
        for (var i = 1; i <= turns; i++)
        {
            using var response = await StartAskAsync(chat, token, $"question {i}");
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            await response.Content.ReadAsStringAsync();
        }
    }

    private static AiChatEvent[] MemoryAndSummaryTurn(string memory, string summary, int covers) =>
    [
        FakeAiChatClient.Meta(), new AiTokenEvent("Noted."), new AiMemoryEvent(memory), new AiSummaryEvent(summary, covers), FakeAiChatClient.Done(),
    ];

    private async Task<List<ChatMessageItem>> MessagesAsync(Guid chat, string token) =>
        (await ApiClient.ReadAsync<PagedResultOf<ChatMessageItem>>(await Client.GetAsync($"/api/chats/{chat}/messages", token))).Items;

    private async Task<List<MemoryItem>> MemoriesAsync(string token) =>
        await ApiClient.ReadAsync<List<MemoryItem>>(await Client.GetAsync("/api/me/memories", token));

    [SqlServerFact]
    public async Task When_the_audit_row_of_a_turn_cannot_be_written_neither_the_memory_nor_the_summary_nor_the_answer_persists()
    {
        var token = await NewUserTokenAsync();
        var chat = (await ApiClient.ReadAsync<ChatSummary>(await Client.PostAsync("/api/chats", new CreateChatRequest(null), token))).Id;
        await FillAsync(chat, token, 4);

        var memory = Words.Unique("prefers short answers");
        await ExecuteAsync(
            $"CREATE TRIGGER [{TriggerName}] ON dbo.AuditLogs AFTER INSERT AS " +
            "IF EXISTS (SELECT 1 FROM inserted WHERE Action = N'chat.message_answered') THROW 50001, N'audit blocked', 1;");
        try
        {
            // The turn cannot be saved, so the client is not promised anything about how the stream ends: only what persists matters.
            await Record.ExceptionAsync(async () =>
            {
                using var response = await StartAskAsync(chat, token, "question 5", MemoryAndSummaryTurn(memory, "must not be kept", 4));
                await response.Content.ReadAsStringAsync();
            });
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER [{TriggerName}]");
        }

        (await MemoriesAsync(token)).ShouldBeEmpty(); // no memory without its audit row
        var messages = await MessagesAsync(chat, token);
        messages.Count.ShouldBe(9); // the 8 earlier messages and the question; no assistant message of the failed turn
        messages[^1].Role.ShouldBe(ChatRole.User);
        using var next = await StartAskAsync(chat, token, "question 6");
        (await next.Content.ReadAsStringAsync()).ShouldContain("event: done");
        Ai.Requests.Single().History.Summary.ShouldBeNull(); // no summary without its audit row
        Ai.Requests.Single().Memories.ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task With_the_failure_gone_the_same_turn_saves_the_memory_and_the_summary_together()
    {
        var token = await NewUserTokenAsync();
        var chat = (await ApiClient.ReadAsync<ChatSummary>(await Client.PostAsync("/api/chats", new CreateChatRequest(null), token))).Id;
        await FillAsync(chat, token, 4);

        var memory = Words.Unique("prefers short answers");
        using (var turn = await StartAskAsync(chat, token, "question 5", MemoryAndSummaryTurn(memory, "kept summary", 4)))
        {
            (await turn.Content.ReadAsStringAsync()).ShouldContain("event: done");
        }

        (await MemoriesAsync(token)).Select(m => m.Text).ShouldBe([memory]);
        using var next = await StartAskAsync(chat, token, "question 6");
        await next.Content.ReadAsStringAsync();
        Ai.Requests.Single().History.Summary.ShouldBe("kept summary");
    }
}
