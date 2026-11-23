using System.Globalization;
using System.Text.Json;
using DocuMind.Api.Chats;
using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Documents;
using DocuMind.Application.Memories;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// The smart turn over real HTTP, a real database and a scripted AI service (M5). N2: what a turn sends (memories, summary,
/// un-summarised messages, folder names, never an e-mail or a token). N3: the <c>memory</c> event. N4: the <c>summary</c> event.
/// N5: the refusal flags. N6: the audit row stays text-free. Every test that counts memories uses users created for it.
/// </summary>
public class SmartChatTests(ChatApiFactory factory) : IClassFixture<ChatApiFactory>, IAsyncLifetime
{
    private const string Question = "What is the notice period for resignation?";

    /// <summary>The ways the number "2345 6789 0123" could survive in a row: whole, in halves, with dashes, or run together.</summary>
    private static readonly string[] AadhaarForms = ["2345 6789 0123", "2345 6789", "6789 0123", "2345-6789-0123", "234567890123"];

    private sealed record Caller(string Token, Guid UserId, string Email, string Password, string RefreshCookie);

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
        var email = $"smart-{Guid.NewGuid():N}@documind.test";
        await Client.CreateUserAsync(_world.Admin.Token, role, password, email);
        var login = await Client.LoginAsync(email, password);
        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return new Caller(login.AccessToken, login.Body!.User.Id, email, password, login.RefreshCookie!);
    }

    private async Task<Guid> CreateChatAsync(string token)
    {
        var response = await Client.PostAsync("/api/chats", new CreateChatRequest(null), token);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ApiClient.ReadAsync<ChatSummary>(response)).Id;
    }

    /// <summary>Meta, a short answer, whatever goes in between, then done with the given flags.</summary>
    private static AiChatEvent[] Turn(string[]? flags, params AiChatEvent[] between) =>
        [FakeAiChatClient.Meta(), new AiTokenEvent("Noted."), .. between, FakeAiChatClient.Done(120, 12, false, flags ?? [])];

    private async Task<(string Raw, List<SseEvent> Events)> AskWithScriptAsync(
        Guid chat, string token, string question, Func<AiChatRequest, CancellationToken, IAsyncEnumerable<AiChatEvent>>? script)
    {
        Ai.Reset();
        if (script is not null)
        {
            Ai.Script = script;
        }

        using var response = await Client.SendAsync(
            HttpMethod.Post, $"/api/chats/{chat}/messages", new SendMessageRequest(question), token, completion: HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var raw = await response.Content.ReadAsStringAsync();
        return (raw, Sse.Parse(raw));
    }

    private Task<(string Raw, List<SseEvent> Events)> AskAsync(Guid chat, string token, string question = Question, AiChatEvent[]? events = null)
    {
        Func<AiChatRequest, CancellationToken, IAsyncEnumerable<AiChatEvent>>? script = null;
        if (events is not null)
        {
            script = (_, _) => FakeAiChatClient.Events(events);
        }

        return AskWithScriptAsync(chat, token, question, script);
    }

    /// <summary>A turn in a chat of its own in which the AI service asks to remember <paramref name="text"/>.</summary>
    private async Task<Guid> RememberAsync(Caller caller, string text, params string[] flags)
    {
        var chat = await CreateChatAsync(caller.Token);
        await AskAsync(chat, caller.Token, $"Remember that {text}", Turn(flags, new AiMemoryEvent(text)));
        return chat;
    }

    /// <summary>Asks <paramref name="turns"/> questions ("question 1", ...) with the default answer: two messages each.</summary>
    private async Task FillChatAsync(Guid chat, string token, int turns)
    {
        for (var i = 1; i <= turns; i++)
        {
            await AskAsync(chat, token, $"question {i}");
        }
    }

    private async Task<List<MemoryItem>> MemoriesOfAsync(Caller caller)
    {
        var response = await Client.GetAsync("/api/me/memories", caller.Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await ApiClient.ReadAsync<List<MemoryItem>>(response);
    }

    private async Task<List<AuditLogItem>> AuditAsync(string actionPrefix) =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await Client.GetAsync($"/api/admin/audit?pageSize=200&action={actionPrefix}", _world.Admin.Token))).Items;

    /// <summary>The audit row of a chat's only turn (the row is written when the turn ends, which can be just after the client read the last byte).</summary>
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

    private static List<string> FlagsOf(AuditLogItem row) => (row.GuardrailFlags ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

    private async Task<DocumentSummary> ReadyDocumentAsync(Guid folderId, string name)
    {
        var document = await PdfUploads.UploadOkAsync(Client, _world.Admin.Token, folderId, name);
        await PdfUploads.MarkIngestedAsync(factory, document.Id);
        return document;
    }

    // --- N2: what a turn sends -------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_turn_sends_the_callers_memories_oldest_first_with_their_ids()
    {
        var caller = await NewCallerAsync();
        var first = Words.Unique("prefers short answers");
        var second = Words.Unique("always answer in tables");
        await RememberAsync(caller, first);
        await RememberAsync(caller, second);
        var chat = await CreateChatAsync(caller.Token);

        await AskAsync(chat, caller.Token);

        var request = Ai.Requests.Single();
        request.Memories.Select(m => m.Text).ShouldBe([first, second]);
        request.Memories.Select(m => m.Id).ShouldBe((await MemoriesOfAsync(caller)).Select(m => m.Id));
    }

    [SqlServerFact]
    public async Task A_turn_never_sends_another_users_memories()
    {
        var owner = await NewCallerAsync();
        var asker = await NewCallerAsync();
        var secret = Words.Unique("owner works in the pune office");
        await RememberAsync(owner, secret);
        var chat = await CreateChatAsync(asker.Token);

        await AskAsync(chat, asker.Token);

        var request = Ai.Requests.Single();
        request.Memories.ShouldBeEmpty();
        JsonSerializer.Serialize(request, ApiClient.Json).ShouldNotContain(secret);
    }

    [SqlServerFact]
    public async Task After_a_delete_the_next_request_omits_the_memory()
    {
        var caller = await NewCallerAsync();
        var doomed = Words.Unique("doomed preference");
        var kept = Words.Unique("kept preference");
        await RememberAsync(caller, doomed);
        await RememberAsync(caller, kept);
        var chat = await CreateChatAsync(caller.Token);
        await AskAsync(chat, caller.Token);
        Ai.Requests.Single().Memories.Select(m => m.Text).ShouldBe([doomed, kept]);
        var id = (await MemoriesOfAsync(caller)).Single(m => m.Text == doomed).Id;

        (await Client.SendAsync(HttpMethod.Delete, $"/api/me/memories/{id}", null, caller.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AskAsync(chat, caller.Token);

        var request = Ai.Requests.Single();
        request.Memories.Select(m => m.Text).ShouldBe([kept]);
        JsonSerializer.Serialize(request, ApiClient.Json).ShouldNotContain(doomed);
    }

    [SqlServerFact]
    public async Task A_viewer_sends_the_name_of_the_one_folder_they_may_read_and_no_other_name()
    {
        var chat = await CreateChatAsync(_world.Viewer.Token);

        await AskAsync(chat, _world.Viewer.Token);

        var request = Ai.Requests.Single();
        request.Folders.ShouldBe([new AiChatFolder(_world.CircularsId, "Public Circulars")]);
        request.AllowedFolderIds.ShouldBe([_world.CircularsId]);
        JsonSerializer.Serialize(request, ApiClient.Json).ShouldNotContain("Internal Policies"); // the Viewer has no grant on that folder
    }

    [SqlServerFact]
    public async Task A_manager_sends_the_names_of_both_folders_and_an_admin_the_names_of_every_folder()
    {
        var managerChat = await CreateChatAsync(_world.Manager.Token);
        await AskAsync(managerChat, _world.Manager.Token);
        var managerRequest = Ai.Requests.Single();
        var adminChat = await CreateChatAsync(_world.Admin.Token);
        await AskAsync(adminChat, _world.Admin.Token);
        var adminRequest = Ai.Requests.Single();

        managerRequest.Folders.ShouldBe(
            [new AiChatFolder(_world.CircularsId, "Public Circulars"), new AiChatFolder(_world.PoliciesId, "Internal Policies")], ignoreOrder: true);
        var shown = await ApiClient.ReadAsync<List<Application.Folders.FolderSummary>>(await Client.GetAsync("/api/folders", _world.Admin.Token));
        adminRequest.Folders.Select(f => (f.Id, f.Name)).ShouldBe(shown.Select(f => (f.Id, f.Name)), ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task The_folder_names_cover_exactly_the_allowed_folders_and_a_user_without_grants_sends_none()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);

        await AskAsync(chat, caller.Token);

        var request = Ai.Requests.Single();
        request.AllowedFolderIds.ShouldBeEmpty();
        request.Folders.ShouldBeEmpty();
        var viewerChat = await CreateChatAsync(_world.Viewer.Token);
        await AskAsync(viewerChat, _world.Viewer.Token);
        var viewerRequest = Ai.Requests.Single();
        viewerRequest.Folders.Select(f => f.Id).ShouldBe(viewerRequest.AllowedFolderIds, ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task The_serialised_request_holds_no_token_secret_email_or_password_even_with_memories_and_a_summary()
    {
        var caller = await NewCallerAsync();
        await RememberAsync(caller, Words.Unique("prefers short answers"));
        var chat = await CreateChatAsync(caller.Token);
        await FillChatAsync(chat, caller.Token, 4); // 8 messages: the AI service keeps the last 6 live, so a summary covers at most 2
        await AskAsync(chat, caller.Token, "question 5", Turn(["summary_refreshed"], new AiSummaryEvent("The user asked three questions.", 2)));

        await AskAsync(chat, caller.Token, "question 6");

        var json = JsonSerializer.Serialize(Ai.Requests.Single(), ApiClient.Json);
        json.ShouldContain("The user asked three questions."); // the request really does carry memories and a summary
        json.ShouldNotContain(caller.Token);
        json.ShouldNotContain(factory.JwtSigningKey);
        json.ShouldNotContain(factory.InternalApiKey);
        json.ShouldNotContain(caller.Password);
        json.ShouldNotContain(caller.Email);
        json.ShouldNotContain("@");
        json.ShouldNotContain(caller.RefreshCookie);
    }

    [SqlServerFact]
    public async Task A_turn_sends_every_message_of_the_chat_up_to_the_newest_20_oldest_first()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);
        await FillChatAsync(chat, caller.Token, 12); // 24 messages

        await AskAsync(chat, caller.Token, "question 13");

        var history = Ai.Requests.Single().History.Messages;
        history.Count.ShouldBe(20);
        history[0].Content.ShouldBe("question 3"); // the first four messages (questions 1 and 2 and their answers) fall off the front
        history.Where(m => m.Role == "user").Select(m => m.Content).ShouldBe(Enumerable.Range(3, 10).Select(i => $"question {i}"));
        history.Select((m, index) => (m.Role, Expected: index % 2 == 0 ? "user" : "assistant")).ShouldAllBe(pair => pair.Role == pair.Expected);
    }

    // --- N4: the summary event ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_summary_event_never_reaches_the_client_and_the_next_request_carries_the_summary_and_only_the_messages_after_it()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);
        await FillChatAsync(chat, caller.Token, 4); // 8 messages
        const string summary = "The user asked four questions about leave.";

        var (raw, events) = await AskAsync(chat, caller.Token, "question 5", Turn(["summary_refreshed"], new AiSummaryEvent(summary, 2)));
        await AskAsync(chat, caller.Token, "question 6");

        Sse.Names(events).ShouldBe("meta,token,done");
        raw.ShouldNotContain("event: summary");
        raw.ShouldNotContain(summary);
        var request = Ai.Requests.Single();
        request.History.Summary.ShouldBe(summary);
        // The AI service keeps the last 6 messages live, so of the 8 it was sent it covers at most 2 (a larger claim is clamped to that).
        request.History.Messages.Count.ShouldBe(8); // the 8 messages minus the first 2, plus question 5 and its answer
        request.History.Messages[0].Content.ShouldBe("question 2");
        request.History.Messages.Where(m => m.Role == "user").Select(m => m.Content).ShouldBe(["question 2", "question 3", "question 4", "question 5"]);
    }

    [SqlServerFact]
    public async Task A_summary_over_4000_characters_is_ignored_and_the_turn_is_still_answered()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);
        await FillChatAsync(chat, caller.Token, 4);

        var (_, events) = await AskAsync(chat, caller.Token, "question 5", Turn(null, new AiSummaryEvent(new string('s', 4001), 4)));
        await AskAsync(chat, caller.Token, "question 6");

        Sse.Names(events).ShouldBe("meta,token,done");
        var request = Ai.Requests.Single();
        request.History.Summary.ShouldBeNull();
        request.History.Messages.Count.ShouldBe(10); // nothing was summarised away
    }

    [SqlServerFact]
    public async Task A_summary_belongs_to_the_chat_of_its_turn_and_never_shows_in_another_chat_or_another_users_chat()
    {
        var caller = await NewCallerAsync();
        var other = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);
        var sibling = await CreateChatAsync(caller.Token);
        var strangers = await CreateChatAsync(other.Token);
        await FillChatAsync(chat, caller.Token, 4);
        await AskAsync(chat, caller.Token, "question 5", Turn(null, new AiSummaryEvent("only for the first chat", 2)));

        await AskAsync(sibling, caller.Token);
        Ai.Requests.Single().History.Summary.ShouldBeNull();
        await AskAsync(strangers, other.Token);
        Ai.Requests.Single().History.Summary.ShouldBeNull();
        await AskAsync(chat, caller.Token);
        Ai.Requests.Single().History.Summary.ShouldBe("only for the first chat");
    }

    [SqlServerFact]
    public async Task A_summary_event_in_a_turn_that_fails_changes_nothing()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);
        await FillChatAsync(chat, caller.Token, 4);

        await AskWithScriptAsync(
            chat, caller.Token, "question 5",
            (_, _) => FakeAiChatClient.Events(
                FakeAiChatClient.Meta(), new AiTokenEvent("x"), new AiSummaryEvent("must not be kept", 4), new AiErrorEvent("llm_unavailable", "down")));
        await AskAsync(chat, caller.Token, "question 6");

        var request = Ai.Requests.Single();
        request.History.Summary.ShouldBeNull();
        JsonSerializer.Serialize(request, ApiClient.Json).ShouldNotContain("must not be kept");
    }

    // --- N3: the memory event ----------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_memory_event_saves_one_memory_never_reaches_the_client_and_is_noted_only_as_a_flag_of_the_turns_audit_row()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);
        var text = Words.Unique("prefers short answers");

        var (raw, events) = await AskAsync(chat, caller.Token, $"Remember that {text}", Turn(["memory_requested"], new AiMemoryEvent(text)));

        Sse.Names(events).ShouldBe("meta,token,done");
        raw.ShouldNotContain("event: memory");
        raw.ShouldNotContain(text);
        (await MemoriesOfAsync(caller)).Select(m => m.Text).ShouldBe([text]);
        var row = await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered);
        FlagsOf(row).ShouldContain("memory_saved");
        FlagsOf(row).ShouldContain("memory_requested");
        (await AuditAsync("memory.")).ShouldNotContain(r => r.UserId == caller.UserId); // no memory.saved row: the flag on the turn's row says it
        JsonSerializer.Serialize(await AuditAsync(string.Empty), ApiClient.Json).ShouldNotContain(text);
    }

    [SqlServerFact]
    public async Task The_assistant_message_of_the_turn_is_saved_with_the_memory()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);

        await AskAsync(chat, caller.Token, "Remember that I like tables", Turn(null, new AiMemoryEvent(Words.Unique("likes tables"))));

        var messages = await ApiClient.ReadAsync<PagedResultOf<ChatMessageItem>>(await Client.GetAsync($"/api/chats/{chat}/messages", caller.Token));
        messages.Items.Select(m => m.Role).ShouldBe([ChatRole.User, ChatRole.Assistant]);
        messages.Items[1].Content.ShouldBe("Noted.");
        (await MemoriesOfAsync(caller)).Count.ShouldBe(1);
    }

    [SqlServerFact]
    public async Task The_21st_memory_is_not_saved_and_the_turn_is_still_answered_with_a_flag_that_says_so()
    {
        var caller = await NewCallerAsync();
        for (var i = 1; i <= 20; i++)
        {
            await RememberAsync(caller, Words.Unique($"preference {i}"));
        }

        (await MemoriesOfAsync(caller)).Count.ShouldBe(20);
        var extra = Words.Unique("one preference too many");
        var chat = await RememberAsync(caller, extra);

        (await MemoriesOfAsync(caller)).ShouldNotContain(m => m.Text == extra);
        (await MemoriesOfAsync(caller)).Count.ShouldBe(20);
        var row = await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered);
        FlagsOf(row).ShouldContain("memory_not_saved");
        FlagsOf(row).ShouldNotContain("memory_saved");
        var next = await CreateChatAsync(caller.Token);
        await AskAsync(next, caller.Token);
        Ai.Requests.Single().Memories.Count.ShouldBe(20); // all twenty are sent, no more
    }

    [SqlServerFact]
    public async Task A_duplicate_memory_is_not_added_whatever_its_case_or_spacing()
    {
        var caller = await NewCallerAsync();
        var text = Words.Unique("prefers short answers");
        await RememberAsync(caller, text);

        var again = await RememberAsync(caller, $"  {text.ToUpperInvariant()}  ");

        (await MemoriesOfAsync(caller)).Select(m => m.Text).ShouldBe([text]);
        FlagsOf(await WaitForAuditAsync(again, AuditActions.ChatMessageAnswered)).ShouldContain("memory_not_saved");
    }

    [SqlServerFact]
    public async Task A_memory_text_over_200_characters_is_not_saved()
    {
        var caller = await NewCallerAsync();

        var chat = await RememberAsync(caller, Words.Unique("long preference") + new string('x', 200));

        (await MemoriesOfAsync(caller)).ShouldBeEmpty();
        FlagsOf(await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered)).ShouldContain("memory_not_saved");
    }

    [SqlServerFact]
    public async Task A_memory_text_of_exactly_200_characters_is_saved()
    {
        var caller = await NewCallerAsync();
        var text = new string('x', 200);

        await RememberAsync(caller, text);

        (await MemoriesOfAsync(caller)).Select(m => m.Text).ShouldBe([text]);
    }

    [SqlServerTheory]
    [InlineData("my email is pii.leak.check@example.com", "pii.leak.check")]
    [InlineData("call me on +91 98765 43210", "98765 43210")]
    [InlineData("my Aadhaar is 2345 6789 0123", "2345 6789")]
    [InlineData("my PAN is ABCDE1234F", "ABCDE1234F")]
    [InlineData("my pan is abcde1234f", "abcde1234f")]
    public async Task A_memory_with_personal_data_is_not_saved_and_leaves_nothing_of_it_in_the_audit(string text, string fragment)
    {
        var caller = await NewCallerAsync();

        var chat = await RememberAsync(caller, text, "input_pii_detected");

        (await MemoriesOfAsync(caller)).ShouldBeEmpty();
        var row = await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered);
        FlagsOf(row).ShouldContain("memory_not_saved");
        JsonSerializer.Serialize(await AuditAsync(string.Empty), ApiClient.Json).ShouldNotContain(fragment);
    }

    [SqlServerFact]
    public async Task A_turn_that_fails_or_is_blocked_after_a_memory_event_saves_no_memory()
    {
        var caller = await NewCallerAsync();
        var secret = await ReadyDocumentAsync(_world.PoliciesId, "Executive salaries.pdf"); // a folder the new user cannot read
        var text = Words.Unique("must not be saved");
        var memory = new AiMemoryEvent(text);
        var scripts = new Dictionary<string, Func<AiChatRequest, CancellationToken, IAsyncEnumerable<AiChatEvent>>>
        {
            ["an error event"] = (_, _) => FakeAiChatClient.Events(
                FakeAiChatClient.Meta(), new AiTokenEvent("x"), memory, new AiErrorEvent("llm_unavailable", "down")),
            ["a blocked answer"] = (_, _) => FakeAiChatClient.Events(
                FakeAiChatClient.Meta(), new AiTokenEvent("x"), memory, new AiErrorEvent("canary_leaked", "blocked")),
            ["a cut stream"] = (_, _) => FakeAiChatClient.EventsThenCut(FakeAiChatClient.Meta(), new AiTokenEvent("x"), memory),
            ["no done event"] = (_, _) => FakeAiChatClient.Events(FakeAiChatClient.Meta(), new AiTokenEvent("x"), memory),
            ["a citation the caller may not read"] = (_, _) => FakeAiChatClient.Events(
                FakeAiChatClient.Meta(), new AiTokenEvent("x"), memory,
                new AiCitationsEvent([new AiCitation(1, secret.Id, "Executive salaries.pdf", 2)]), FakeAiChatClient.Done()),
            ["a refusal"] = (_, _) => FakeAiChatClient.Events(
                FakeAiChatClient.Meta(), new AiTokenEvent("I cannot help."), memory, FakeAiChatClient.Done(1, 1, false, "out_of_scope")),
        };

        foreach (var (name, script) in scripts)
        {
            var chat = await CreateChatAsync(caller.Token);
            await AskWithScriptAsync(chat, caller.Token, "Remember that " + text, script);

            (await MemoriesOfAsync(caller)).ShouldBeEmpty($"a memory was saved after {name}");
        }
    }

    // --- N5: the refusal flags ---------------------------------------------------------------------------------------------------

    [SqlServerTheory]
    [InlineData("out_of_scope")]
    [InlineData("input_harmful")]
    public async Task The_out_of_scope_and_harmful_flags_give_the_refused_outcome_and_the_refused_audit_action(string flag)
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);

        var (_, events) = await AskAsync(chat, caller.Token, "Tell me a joke", Turn([flag]));

        var row = await WaitForAuditAsync(chat, AuditActions.ChatMessageRefused);
        row.Action.ShouldBe("chat.message_refused");
        row.Outcome.ShouldBe(AuditOutcome.Denied);
        FlagsOf(row).ShouldBe([flag]);
        events[^1].Data.GetProperty("guardrailFlags").EnumerateArray().Select(f => f.GetString()).ShouldBe([flag]);
    }

    // --- N6: the audit stays text-free -------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_question_with_an_Aadhaar_number_leaves_none_of_its_digits_in_any_audit_row_or_log_line()
    {
        var caller = await NewCallerAsync();
        var chat = await CreateChatAsync(caller.Token);

        await AskAsync(chat, caller.Token, "My Aadhaar number is 2345 6789 0123, what is the leave policy?", Turn(["input_pii_detected"]));

        var row = await WaitForAuditAsync(chat, AuditActions.ChatMessageAnswered);
        FlagsOf(row).ShouldBe(["input_pii_detected"]);
        var audit = JsonSerializer.Serialize(await AuditAsync(string.Empty), ApiClient.Json);
        foreach (var form in AadhaarForms)
        {
            audit.ShouldNotContain(form);
        }

        var logs = string.Join(
            "\n",
            factory.Sink.Events.Select(e => e.RenderMessage(CultureInfo.InvariantCulture) + " " + string.Join(" ", e.Properties.Values.Select(v => v.ToString()))));
        logs.ShouldNotContain("2345 6789");
        logs.ShouldNotContain("234567890123");
    }
}
