using System.Net.Http.Headers;
using System.Text.Json;
using DocuMind.Api.Chats;
using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Documents;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.Data.SqlClient;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

public sealed class ChatApiFactory : ApiFactory
{
    public CollectingSink Sink { get; } = new();

    protected override void ConfigureExtraServices(IServiceCollection services) => services.AddSingleton<ILogEventSink>(Sink);
}

/// <summary>
/// The chat over real HTTP, a real database and a scripted AI service (ADR-010, ADR-011): privacy of chats (C11), a turn's persistence
/// (C12), what the AI service is sent (C13), the permission re-check of citations (C14), failures and aborts (C15), audit rows (C16)
/// and the framing of the stream.
/// </summary>
public class ChatEndpointTests(ChatApiFactory factory) : IClassFixture<ChatApiFactory>, IAsyncLifetime
{
    private const string Question = "What is the notice period for resignation?";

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

    // --- helpers ---------------------------------------------------------------------------------------------------------

    private async Task<Guid> CreateChatAsync(string token, string? title = null)
    {
        var response = await Client.PostAsync("/api/chats", new CreateChatRequest(title), token);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ApiClient.ReadAsync<ChatSummary>(response)).Id;
    }

    private Task<HttpResponseMessage> StartAskAsync(Guid chatId, string token, string content = Question) =>
        Client.SendAsync(
            HttpMethod.Post, $"/api/chats/{chatId}/messages", new SendMessageRequest(content), token, completion: HttpCompletionOption.ResponseHeadersRead);

    /// <summary>Asks and reads the whole stream. The stream is parsed strictly, so every call also checks the framing.</summary>
    private async Task<(HttpResponseMessage Response, List<SseEvent> Events)> AskAsync(Guid chatId, string token, string content = Question)
    {
        Ai.Reset();
        return await AskWithCurrentScriptAsync(chatId, token, content);
    }

    private async Task<(HttpResponseMessage Response, List<SseEvent> Events)> AskWithCurrentScriptAsync(Guid chatId, string token, string content = Question)
    {
        var response = await StartAskAsync(chatId, token, content);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (response, await Sse.ReadAllAsync(response));
    }

    private async Task<List<ChatMessageItem>> MessagesAsync(Guid chatId, string token)
    {
        var response = await Client.GetAsync($"/api/chats/{chatId}/messages", token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ApiClient.ReadAsync<PagedResultOf<ChatMessageItem>>(response)).Items;
    }

    private async Task<List<AuditLogItem>> AuditAsync(string actionPrefix = "chat.") =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await Client.GetAsync($"/api/admin/audit?pageSize=200&action={actionPrefix}", _world.Admin.Token))).Items;

    /// <summary>Audit rows are written when the turn ends, which can be just after the client has read the last byte (or gone).</summary>
    private async Task<AuditLogItem> WaitForAuditAsync(Guid chatId, string action)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var found = (await AuditAsync(action)).SingleOrDefault(row => row.ResourceId == chatId.ToString());
            if (found is not null)
            {
                return found;
            }

            (DateTime.UtcNow < deadline).ShouldBeTrue($"no {action} audit row for the chat appeared");
            await Task.Delay(50);
        }
    }

    private async Task<DocumentSummary> ReadyDocumentAsync(Guid folderId, string name)
    {
        var document = await PdfUploads.UploadOkAsync(Client, _world.Admin.Token, folderId, name);
        await PdfUploads.MarkIngestedAsync(factory, document.Id);
        return document;
    }

    private static string Describe(IEnumerable<string> lines) => string.Join(" | ", lines);

    private List<string> ErrorsSince(int from) => factory.Sink.Events.Skip(from).Where(e => e.Level >= LogEventLevel.Error)
        .Select(e => $"{e.Level}: {e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)} | {e.Exception?.GetType().Name}")
        .ToList();

    // --- C11: chats are private --------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Creating_a_chat_returns_201_with_the_chat_and_no_location_because_no_route_reads_a_single_chat()
    {
        var response = await Client.PostAsync("/api/chats", new { }, _world.Viewer.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var chat = await ApiClient.ReadAsync<ChatSummary>(response);
        response.Headers.Location.ShouldBeNull();
        chat.Title.ShouldBe("New chat");
        chat.Id.ShouldNotBe(Guid.Empty);
    }

    [SqlServerFact]
    public async Task A_user_lists_only_their_own_chats_and_an_Admin_does_not_see_them_either()
    {
        var mine = await CreateChatAsync(_world.Viewer.Token, "viewer chat " + Guid.NewGuid().ToString("N"));
        var theirs = await CreateChatAsync(_world.Manager.Token, "manager chat " + Guid.NewGuid().ToString("N"));

        var viewerList = (await ApiClient.ReadAsync<PagedResultOf<ChatSummary>>(await Client.GetAsync("/api/chats?pageSize=200", _world.Viewer.Token))).Items;
        var adminList = (await ApiClient.ReadAsync<PagedResultOf<ChatSummary>>(await Client.GetAsync("/api/chats?pageSize=200", _world.Admin.Token))).Items;

        viewerList.Select(c => c.Id).ShouldContain(mine);
        viewerList.Select(c => c.Id).ShouldNotContain(theirs);
        adminList.Select(c => c.Id).ShouldNotContain(mine);
        adminList.Select(c => c.Id).ShouldNotContain(theirs);
    }

    [SqlServerFact]
    public async Task Someone_elses_chat_is_a_404_to_read_ask_in_or_delete_for_everybody_Admin_included_and_stays_untouched()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        await AskAsync(chat, _world.Viewer.Token);
        Ai.Reset();

        foreach (var intruder in new[] { _world.Manager.Token, _world.Admin.Token })
        {
            (await Client.GetAsync($"/api/chats/{chat}/messages", intruder)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await StartAskAsync(chat, intruder)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Client.SendAsync(HttpMethod.Delete, $"/api/chats/{chat}", null, intruder)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        Ai.Requests.ShouldBeEmpty(); // the AI service was never called for somebody else's chat
        (await MessagesAsync(chat, _world.Viewer.Token)).Count.ShouldBe(2); // untouched
    }

    [SqlServerFact]
    public async Task An_unknown_chat_is_the_same_404_as_somebody_elses_and_a_malformed_id_is_a_404_too()
    {
        var unknown = await Client.GetAsync($"/api/chats/{Guid.NewGuid()}/messages", _world.Viewer.Token);
        var chat = await CreateChatAsync(_world.Manager.Token);
        var others = await Client.GetAsync($"/api/chats/{chat}/messages", _world.Viewer.Token);

        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        others.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var a = await ApiClient.ReadJsonAsync(unknown);
        var b = await ApiClient.ReadJsonAsync(others);
        a.GetProperty("code").GetString().ShouldBe("Chat.NotFound");
        b.GetProperty("code").GetString().ShouldBe(a.GetProperty("code").GetString());
        b.GetProperty("detail").GetString().ShouldBe(a.GetProperty("detail").GetString());
        (await Client.GetAsync("/api/chats/not-a-guid/messages", _world.Viewer.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerFact]
    public async Task Deleting_a_chat_removes_it_and_its_messages_and_audits_the_deletion()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        await AskAsync(chat, _world.Viewer.Token);

        var deleted = await Client.SendAsync(HttpMethod.Delete, $"/api/chats/{chat}", null, _world.Viewer.Token);

        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Client.GetAsync($"/api/chats/{chat}/messages", _world.Viewer.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await using var connection = new SqlConnection(factory.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var count = new SqlCommand("SELECT COUNT(*) FROM ChatMessages WHERE ChatId = @id", connection);
        count.Parameters.AddWithValue("@id", chat);
        Convert.ToInt32(await count.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(0); // the foreign key cascades
        (await WaitForAuditAsync(chat, AuditActions.ChatDeleted)).UserId.ShouldBe(_world.Viewer.User.Id);
    }

    // --- C12: a turn is persisted --------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_full_turn_saves_the_question_first_then_the_answer_with_everything_that_describes_it()
    {
        var document = await ReadyDocumentAsync(_world.CircularsId, "Notice period.pdf");
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta("model-x"), new AiTokenEvent("Three months "), new AiTokenEvent("[1]."),
            new AiCitationsEvent([new AiCitation(1, document.Id, "Notice period.pdf", 4)]), FakeAiChatClient.Done(150, 9, fallbackUsed: true));

        var (_, events) = await AskWithCurrentScriptAsync(chat, _world.Viewer.Token);

        Sse.Names(events).ShouldBe("meta,token,token,citations,done");
        var messages = await MessagesAsync(chat, _world.Viewer.Token);
        messages.Count.ShouldBe(2);
        messages[0].Role.ShouldBe(ChatRole.User);
        messages[0].Content.ShouldBe(Question);
        messages[0].CreatedAt.ShouldBeLessThan(messages[1].CreatedAt);
        var answer = messages[1];
        answer.Role.ShouldBe(ChatRole.Assistant);
        answer.Content.ShouldBe("Three months [1].");
        answer.Citations.ShouldBe([new AiCitation(1, document.Id, "Notice period.pdf", 4)]);
        answer.Intent.ShouldBe("document_question");
        answer.Model.ShouldBe("model-x");
        answer.TemplateVersion.ShouldBe("system.v1");
        answer.TokensIn.ShouldBe(150);
        answer.TokensOut.ShouldBe(9);
        answer.FallbackUsed.ShouldBeTrue();
        events[^1].Data.GetProperty("messageId").GetGuid().ShouldBe(answer.Id);
        events[^1].Data.GetProperty("tokensIn").GetInt32().ShouldBe(150);
        events[^1].Data.GetProperty("fallbackUsed").GetBoolean().ShouldBeTrue();
    }

    [SqlServerFact]
    public async Task The_question_is_already_saved_while_the_answer_is_still_streaming_and_the_assistant_message_is_not_yet()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Ai.Reset();
        Ai.Script = (_, token) => FakeAiChatClient.EventsThenWait(
            sent, release.Task, [FakeAiChatClient.Meta(), new AiTokenEvent("Three ")], [new AiTokenEvent("months."), FakeAiChatClient.Done()], token);

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var midStream = await MessagesAsync(chat, _world.Viewer.Token);
        release.SetResult();
        var events = await Sse.ReadAllAsync(response);

        midStream.Select(m => m.Role).ShouldBe([ChatRole.User]);
        midStream[0].Content.ShouldBe(Question);
        Sse.Names(events).ShouldBe("meta,token,token,done");
        (await MessagesAsync(chat, _world.Viewer.Token)).Count.ShouldBe(2);
    }

    [SqlServerFact]
    public async Task The_first_question_names_the_chat()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        await AskAsync(chat, _world.Viewer.Token, "  What is the\nnotice period for resignation?  ");

        var list = (await ApiClient.ReadAsync<PagedResultOf<ChatSummary>>(await Client.GetAsync("/api/chats?pageSize=200", _world.Viewer.Token))).Items;
        list.Single(c => c.Id == chat).Title.ShouldBe("What is the notice period for resignation?");
    }

    [SqlServerFact]
    public async Task The_events_of_the_stream_use_the_framing_of_the_contract_and_the_headers_a_proxy_needs()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta(), new AiTokenEvent("Line one\nLine two with \"quotes\" and <b>tags</b> and \u2028 separators"), FakeAiChatClient.Done());

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.GetValues("X-Accel-Buffering").ShouldBe(["no"]);
        response.Content.Headers.ContentEncoding.ShouldBeEmpty(); // no compression: it would hold events back
        response.Headers.Contains("X-Correlation-Id").ShouldBeTrue();
        raw.ShouldStartWith("event: meta\ndata: {");
        var events = Sse.Parse(raw); // strict: exactly an event line, ONE data line, a blank line
        Sse.Names(events).ShouldBe("meta,token,done");
        events[0].Data.GetProperty("intent").GetString().ShouldBe("document_question");
        events[0].Data.GetProperty("templateVersion").GetString().ShouldBe("system.v1");
        events[1].Data.GetProperty("text").GetString().ShouldBe("Line one\nLine two with \"quotes\" and <b>tags</b> and \u2028 separators");
        events[2].Data.EnumerateObject().Select(p => p.Name).ShouldBe(["tokensIn", "tokensOut", "fallbackUsed", "guardrailFlags", "messageId"], ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task Every_event_is_flushed_the_moment_it_is_sent_and_not_held_back_until_the_end()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Ai.Reset();
        Ai.Script = (_, token) => FakeAiChatClient.EventsThenWait(
            sent, release.Task, [FakeAiChatClient.Meta(), new AiTokenEvent("first token")], [new AiTokenEvent("second token"), FakeAiChatClient.Done()], token);

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var meta = await Sse.ReadNextAsync(reader);
        var first = await Sse.ReadNextAsync(reader); // arrives while the server is still waiting for the rest
        sent.Task.IsCompleted.ShouldBeTrue("the upstream has sent its first events");
        release.Task.IsCompleted.ShouldBeFalse("the answer is NOT finished: these events were not buffered until the end");
        release.SetResult();
        var second = await Sse.ReadNextAsync(reader);
        var done = await Sse.ReadNextAsync(reader);

        Sse.Names([meta, first, second, done]).ShouldBe("meta,token,token,done");
        first.Data.GetProperty("text").GetString().ShouldBe("first token");
    }

    // --- C9: input checks ------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_question_of_2001_characters_is_a_400_validation_problem_and_the_AI_service_is_never_called()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();

        var response = await StartAskAsync(chat, _world.Viewer.Token, new string('q', 2001));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = await ApiClient.ReadJsonAsync(response);
        problem.GetProperty("code").GetString().ShouldBe("Validation.Failed");
        problem.GetProperty("errors").TryGetProperty("content", out _).ShouldBeTrue();
        Ai.Requests.ShouldBeEmpty();
        (await MessagesAsync(chat, _world.Viewer.Token)).ShouldBeEmpty(); // not even the question was saved
    }

    [SqlServerFact]
    public async Task A_question_of_exactly_2000_characters_is_accepted()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        var (_, events) = await AskAsync(chat, _world.Viewer.Token, new string('q', 2000));

        Sse.Names(events).ShouldBe("meta,token,token,done");
    }

    [SqlServerTheory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_question_is_a_400(string content)
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        var response = await StartAskAsync(chat, _world.Viewer.Token, content);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("Validation.Failed");
    }

    [SqlServerFact]
    public async Task A_request_without_a_body_is_a_400_not_a_stream()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        var response = await Client.SendAsync(HttpMethod.Post, $"/api/chats/{chat}/messages", new StringContent(string.Empty), _world.Viewer.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerFact]
    public async Task A_huge_body_is_refused_with_413_before_it_is_read()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        // A raw string body has a Content-Length, which the limit reads before anything else (TestServer does not enforce the
        // Kestrel feature that stops a chunked body, which the HTTP plumbing tests cover for the whole API).
        var body = "{\"content\":\"" + new string('q', 200_000) + "\"}";

        var response = await Client.SendAsync(HttpMethod.Post, $"/api/chats/{chat}/messages", body, _world.Viewer.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        Ai.Requests.ShouldBeEmpty();
    }

    // --- C13: what the AI service is sent -------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_viewer_sends_only_the_folders_they_may_read_with_their_own_name_role_department_and_language()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        await AskAsync(chat, _world.Viewer.Token);

        var request = Ai.Requests.ShouldHaveSingleItem();
        request.AllowedFolderIds.ShouldBe([_world.CircularsId]); // the Viewer has no grant on Internal Policies
        request.User.ShouldBe(new AiChatUser(
            _world.Viewer.User.Id, _world.Viewer.User.DisplayName, "Viewer", _world.Viewer.User.Department, _world.Viewer.User.Language));
        request.Question.ShouldBe(Question);
        request.ChatId.ShouldBe(chat);
        request.CorrelationId.ShouldNotBeNullOrWhiteSpace();
    }

    [SqlServerFact]
    public async Task A_manager_sends_every_folder_with_a_read_or_write_grant_and_an_admin_sends_every_folder()
    {
        var managerChat = await CreateChatAsync(_world.Manager.Token);
        await AskAsync(managerChat, _world.Manager.Token);
        var managerRequest = Ai.Requests.Single();
        var adminChat = await CreateChatAsync(_world.Admin.Token);
        await AskAsync(adminChat, _world.Admin.Token);
        var adminRequest = Ai.Requests.Single();

        managerRequest.AllowedFolderIds.ShouldBe([_world.CircularsId, _world.PoliciesId], ignoreOrder: true);
        adminRequest.User.Role.ShouldBe("Admin");
        adminRequest.AllowedFolderIds.ShouldContain(_world.CircularsId);
        adminRequest.AllowedFolderIds.ShouldContain(_world.PoliciesId);
        var folders = await ApiClient.ReadAsync<List<DocuMind.Application.Folders.FolderSummary>>(await Client.GetAsync("/api/folders", _world.Admin.Token));
        adminRequest.AllowedFolderIds.ShouldBe(folders.Select(f => f.Id), ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task A_user_without_any_grant_sends_an_empty_list_never_everything()
    {
        var password = TestSecrets.Password();
        var email = $"nogrant-{Guid.NewGuid():N}@documind.test";
        await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password, email);
        var session = await Client.LoginAsync(email, password);
        var chat = await CreateChatAsync(session.AccessToken);

        await AskAsync(chat, session.AccessToken);

        Ai.Requests.Single().AllowedFolderIds.ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task The_history_is_every_message_of_this_chat_only_and_oldest_first_the_AI_service_takes_the_last_six_as_its_window()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        var other = await CreateChatAsync(_world.Viewer.Token);
        await AskAsync(other, _world.Viewer.Token, "a question in ANOTHER chat");
        for (var i = 1; i <= 5; i++)
        {
            await AskAsync(chat, _world.Viewer.Token, $"question {i}");
        }

        await AskAsync(chat, _world.Viewer.Token, "question 6");

        var history = Ai.Requests.Single().History.Messages;
        history.Count.ShouldBe(10); // five questions and five answers: all of them, since the chat has no summary and holds fewer than 20
        history.Select(m => m.Content).ShouldNotContain(content => content.Contains("ANOTHER", StringComparison.Ordinal));
        history.Select(m => m.Role).ShouldBe(["user", "assistant", "user", "assistant", "user", "assistant", "user", "assistant", "user", "assistant"]);
        history.Where(m => m.Role == "user").Select(m => m.Content).ShouldBe(["question 1", "question 2", "question 3", "question 4", "question 5"]);
        Ai.Requests.Single().Question.ShouldBe("question 6");
    }

    [SqlServerFact]
    public async Task The_request_to_the_AI_service_holds_no_token_secret_email_or_password()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        await AskAsync(chat, _world.Viewer.Token);

        var json = JsonSerializer.Serialize(Ai.Requests.Single(), ApiClient.Json);
        json.ShouldNotContain(_world.Viewer.Token);
        json.ShouldNotContain(factory.JwtSigningKey);
        json.ShouldNotContain(factory.InternalApiKey);
        json.ShouldNotContain(factory.ViewerPassword);
        json.ShouldNotContain(_world.Viewer.User.Email);
        json.ShouldNotContain("@");
        json.ShouldNotContain(_world.Viewer.RefreshCookie);
    }

    // --- C14: a citation the caller may not read -----------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_cited_document_the_caller_may_not_read_never_reaches_the_client_the_fallback_is_stored_and_the_block_is_audited()
    {
        var secret = await ReadyDocumentAsync(_world.PoliciesId, "Executive salaries.pdf"); // the Viewer has no grant on this folder
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta(), new AiTokenEvent("The CEO earns a lot "),
            new AiCitationsEvent([new AiCitation(1, secret.Id, "Executive salaries.pdf", 2)]), FakeAiChatClient.Done());

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        var raw = await response.Content.ReadAsStringAsync();
        var events = Sse.Parse(raw);

        Sse.Names(events).ShouldBe("meta,token,error"); // no citations event, no done
        events[^1].Data.GetProperty("code").GetString().ShouldBe("answer_blocked");
        raw.ShouldNotContain(secret.Id.ToString());
        raw.ShouldNotContain("Executive salaries");
        var stored = (await MessagesAsync(chat, _world.Viewer.Token)).Last();
        stored.Content.ShouldBe(ChatFallbackText.NotAnswered(_world.Viewer.User.Language));
        stored.Content.ShouldNotContain("CEO");
        stored.Citations.ShouldBeNull();
        var audit = await WaitForAuditAsync(chat, AuditActions.ChatPermissionLeakBlocked);
        audit.Outcome.ShouldBe(AuditOutcome.Denied);
        audit.GuardrailFlags.ShouldBe("permission_leak_blocked");
        audit.UserId.ShouldBe(_world.Viewer.User.Id);
    }

    [SqlServerFact]
    public async Task A_cited_document_that_does_not_exist_blocks_the_answer_and_is_audited_as_a_failure()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta(), new AiTokenEvent("x"), new AiCitationsEvent([new AiCitation(1, Guid.NewGuid(), "ghost.pdf", 1)]), FakeAiChatClient.Done());

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        var events = await Sse.ReadAllAsync(response);

        Sse.Names(events).ShouldBe("meta,token,error");
        await WaitForAuditAsync(chat, AuditActions.ChatMessageFailed);
    }

    [SqlServerFact]
    public async Task A_cited_document_in_a_readable_folder_is_forwarded()
    {
        var document = await ReadyDocumentAsync(_world.CircularsId, "Readable.pdf");
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta(), new AiTokenEvent("x [1]"), new AiCitationsEvent([new AiCitation(1, document.Id, "Readable.pdf", 1)]), FakeAiChatClient.Done());

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        var events = await Sse.ReadAllAsync(response);

        Sse.Names(events).ShouldBe("meta,token,citations,done");
        events[2].Data.GetProperty("citations")[0].GetProperty("documentId").GetGuid().ShouldBe(document.Id);
        events[2].Data.GetProperty("citations")[0].GetProperty("fileName").GetString().ShouldBe("Readable.pdf");
    }

    // --- C15: failures ---------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task An_AI_service_that_is_down_is_a_502_problem_before_any_stream_byte_and_an_audited_failure()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Down();

        using var response = await StartAskAsync(chat, _world.Viewer.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json"); // not a half-open event stream
        var problem = await ApiClient.ReadJsonAsync(response);
        problem.GetProperty("code").GetString().ShouldBe("Chat.AiUnavailable");
        problem.GetProperty("status").GetInt32().ShouldBe(502);
        var audit = await WaitForAuditAsync(chat, AuditActions.ChatMessageFailed);
        audit.Outcome.ShouldBe(AuditOutcome.Failure);
        var messages = await MessagesAsync(chat, _world.Viewer.Token);
        messages.Select(m => m.Role).ShouldBe([ChatRole.User]); // the question was saved; there is no answer to store
    }

    [SqlServerFact]
    public async Task A_stream_cut_in_the_middle_ends_with_an_error_event_stores_the_fallback_and_audits_a_failure()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.EventsThenCut(FakeAiChatClient.Meta(), new AiTokenEvent("The notice pe"));

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        var events = await Sse.ReadAllAsync(response);

        Sse.Names(events).ShouldBe("meta,token,error");
        events[^1].Data.GetProperty("code").GetString().ShouldBe("llm_unavailable");
        var audit = await WaitForAuditAsync(chat, AuditActions.ChatMessageFailed);
        audit.Outcome.ShouldBe(AuditOutcome.Failure);
        (await MessagesAsync(chat, _world.Viewer.Token)).Last().Content.ShouldBe(ChatFallbackText.Unavailable(_world.Viewer.User.Language));
    }

    [SqlServerFact]
    public async Task A_stream_that_ends_without_done_is_an_error_event_too()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(FakeAiChatClient.Meta(), new AiTokenEvent("The notice pe"));

        using var response = await StartAskAsync(chat, _world.Viewer.Token);
        var events = await Sse.ReadAllAsync(response);

        Sse.Names(events).ShouldBe("meta,token,error");
        await WaitForAuditAsync(chat, AuditActions.ChatMessageFailed);
    }

    [SqlServerFact]
    public async Task A_client_that_aborts_mid_stream_is_audited_as_aborted_stores_no_answer_and_logs_no_error()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Ai.Reset();
        Ai.Script = (_, token) => FakeAiChatClient.EventsThenWait(
            sent, new TaskCompletionSource().Task, [FakeAiChatClient.Meta(), new AiTokenEvent("The notice")], [], token);
        var from = factory.Sink.Events.Count;
        using var abort = new CancellationTokenSource();

        // HttpClient stops listening to its cancellation token once the headers are back, so a browser's "Stop" (AbortController)
        // is reproduced with a message invoker, which hands the token straight to the test server: cancelling it aborts the request
        // exactly like a dropped connection does.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://localhost/api/chats/{chat}/messages") { Content = JsonContent.Create(new SendMessageRequest(Question)) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _world.Viewer.Token);
        using var invoker = new HttpMessageInvoker(factory.Server.CreateHandler());
        using var response = await invoker.SendAsync(request, abort.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await Sse.ReadNextAsync(reader); // meta
        await Sse.ReadNextAsync(reader); // the first token
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await abort.CancelAsync(); // the user pressed Stop

        var audit = await WaitForAuditAsync(chat, AuditActions.ChatMessageAborted);
        audit.Outcome.ShouldBe(AuditOutcome.Failure);
        audit.UserId.ShouldBe(_world.Viewer.User.Id);
        (await MessagesAsync(chat, _world.Viewer.Token)).Select(m => m.Role).ShouldBe([ChatRole.User]); // no assistant message
        ErrorsSince(from).ShouldBeEmpty(Describe(ErrorsSince(from)));
    }

    // --- C16: audit rows ------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task The_audit_row_of_an_answered_turn_has_the_new_columns_and_none_of_the_text()
    {
        var document = await ReadyDocumentAsync(_world.CircularsId, "Audit sources.pdf");
        var chat = await CreateChatAsync(_world.Viewer.Token);
        var marker = Guid.NewGuid().ToString("N");
        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(
            FakeAiChatClient.Meta("model-x"), new AiTokenEvent($"ANSWER-{marker} [1]"),
            new AiCitationsEvent([new AiCitation(1, document.Id, "Audit sources.pdf", 2)]), FakeAiChatClient.Done(150, 9, false, "input_injection_suspected"));

        using var response = await StartAskAsync(chat, _world.Viewer.Token, $"QUESTION-{marker}");
        await Sse.ReadAllAsync(response);

        var row = await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered);
        row.Outcome.ShouldBe(AuditOutcome.Success);
        row.UserId.ShouldBe(_world.Viewer.User.Id);
        row.ResourceType.ShouldBe("Chat");
        row.Intent.ShouldBe("document_question");
        row.Model.ShouldBe("model-x");
        row.TemplateVersion.ShouldBe("system.v1");
        row.TokensIn.ShouldBe(150);
        row.TokensOut.ShouldBe(9);
        row.LatencyMs.ShouldNotBeNull();
        row.LatencyMs.Value.ShouldBeGreaterThanOrEqualTo(0);
        row.GuardrailFlags.ShouldBe("input_injection_suspected");
        JsonSerializer.Deserialize<List<Guid>>(row.SourcesJson!).ShouldBe([document.Id]);
        row.CorrelationId.ShouldNotBeNullOrWhiteSpace();
        var everything = JsonSerializer.Serialize(await AuditAsync(string.Empty), ApiClient.Json);
        everything.ShouldNotContain(marker); // neither the question nor the answer is in any audit row
        everything.ShouldNotContain("Audit sources"); // not even a file name
    }

    [SqlServerFact]
    public async Task A_no_relevant_chunks_answer_a_refusal_and_a_blocked_answer_each_have_their_own_audit_action()
    {
        var noChunks = await CreateChatAsync(_world.Viewer.Token);
        var refused = await CreateChatAsync(_world.Viewer.Token);
        var blocked = await CreateChatAsync(_world.Viewer.Token);

        Ai.Reset();
        Ai.Script = (_, _) => FakeAiChatClient.Events(FakeAiChatClient.Meta("none"), new AiTokenEvent("Not found."), FakeAiChatClient.Done(0, 0, false, "no_relevant_chunks"));
        using (var response = await StartAskAsync(noChunks, _world.Viewer.Token))
        {
            await Sse.ReadAllAsync(response);
        }

        Ai.Script = (_, _) => FakeAiChatClient.Events(FakeAiChatClient.Meta(), new AiTokenEvent("I cannot help."), FakeAiChatClient.Done(50, 4, false, GuardrailFlagNames.Refused));
        using (var response = await StartAskAsync(refused, _world.Viewer.Token))
        {
            await Sse.ReadAllAsync(response);
        }

        Ai.Script = (_, _) => FakeAiChatClient.Events(FakeAiChatClient.Meta(), new AiTokenEvent("leak"), new AiErrorEvent("canary_leaked", "blocked"));
        using (var response = await StartAskAsync(blocked, _world.Viewer.Token))
        {
            await Sse.ReadAllAsync(response);
        }

        (await WaitForAuditAsync(noChunks, AuditActions.ChatNoRelevantChunks)).Outcome.ShouldBe(AuditOutcome.Success);
        (await WaitForAuditAsync(refused, AuditActions.ChatMessageRefused)).Outcome.ShouldBe(AuditOutcome.Denied);
        var blockedRow = await WaitForAuditAsync(blocked, AuditActions.ChatAnswerBlocked);
        blockedRow.Outcome.ShouldBe(AuditOutcome.Denied);
        blockedRow.Details.ShouldEndWith(";error=canary_leaked");
        (await MessagesAsync(blocked, _world.Viewer.Token)).Last().Content.ShouldBe(ChatFallbackText.NotAnswered(_world.Viewer.User.Language));
    }

    [SqlServerFact]
    public async Task Only_an_Admin_can_read_the_audit_log_where_the_chat_rows_are()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);
        await AskAsync(chat, _world.Viewer.Token);

        (await Client.GetAsync("/api/admin/audit?action=chat.", _world.Viewer.Token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Client.GetAsync("/api/admin/audit?action=chat.", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered)).ShouldNotBeNull();
    }

    // --- the guard around the streaming path ----------------------------------------------------------------------------------------

    [SqlServerFact]
    public void The_streaming_use_case_is_resolved_behind_the_same_guard_as_every_other_handler()
    {
        using var scope = factory.Services.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<DocuMind.Application.Abstractions.Messaging.IStreamHandler<SendChatMessageRequest, AiChatEvent>>();

        handler.GetType().Name.ShouldStartWith("GuardedStreamHandler");
        scope.ServiceProvider.GetService<SendChatMessageHandler>().ShouldBeNull(); // the concrete handler cannot be injected around the guard
    }
}
