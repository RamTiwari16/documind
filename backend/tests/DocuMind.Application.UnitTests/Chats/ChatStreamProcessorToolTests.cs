using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// The <c>tool</c> event (M6 plan N5, N6): unlike <c>memory</c> and <c>summary</c> it IS forwarded to the client, but only when its name
/// and status are plain and at most 12 per turn are passed on. The turn's own audit row records the tool events it saw, and the context
/// token appears in no event and in no row.
/// </summary>
public class ChatStreamProcessorToolTests
{
    private readonly ChatWorld _w = new();

    private static AiToolEvent Tool(string name, string status) => new(name, status);

    private async Task<List<AiChatEvent>> RunAsync(ChatTurn turn)
    {
        var started = await _w.Processor().StartAsync(turn, CancellationToken.None);
        var events = new List<AiChatEvent>();
        started.IsSuccess.ShouldBeTrue();
        await foreach (var chatEvent in started.Value)
        {
            events.Add(chatEvent);
        }

        return events;
    }

    private static IEnumerable<(string Name, string Status)> Forwarded(IEnumerable<AiChatEvent> events) =>
        events.OfType<AiToolEvent>().Select(e => (e.Name, e.Status));

    private static List<(string Tool, string Status)> Recorded(AuditEntry entry) =>
        JsonDocument.Parse(entry.Ai!.ToolCallsJson!).RootElement.EnumerateArray()
            .Select(item => (item.GetProperty("tool").GetString()!, item.GetProperty("status").GetString()!)).ToList();

    private void Script(params AiChatEvent[] between) =>
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream([ScriptedAiClient.Meta(), .. between, new AiTokenEvent("Done."), ScriptedAiClient.Done()]);

    [Fact]
    public async Task Tool_events_are_forwarded_to_the_client_in_order_with_their_name_and_status()
    {
        Script(Tool("search_files", "running"), Tool("search_files", "ok"));

        var events = await RunAsync(_w.Turn());

        Forwarded(events).ShouldBe([("search_files", "running"), ("search_files", "ok")]);
        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiToolEvent", "AiToolEvent", "AiTokenEvent", "AiDoneEvent"]);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("ok")]
    [InlineData("denied")]
    [InlineData("error")]
    public async Task All_four_statuses_pass(string status)
    {
        Script(Tool("get_document_info", status));

        Forwarded(await RunAsync(_w.Turn())).ShouldBe([("get_document_info", status)]);
    }

    [Theory]
    [InlineData("Search_Files")]
    [InlineData("search-files")]
    [InlineData("search_files2")]
    [InlineData("")]
    [InlineData("../../etc/passwd")]
    [InlineData("search files")]
    [InlineData("search_files\nevent: error")]
    public async Task A_tool_event_with_a_name_that_is_not_plain_is_dropped(string name)
    {
        Script(Tool(name, "ok"));

        var events = await RunAsync(_w.Turn());

        events.OfType<AiToolEvent>().ShouldBeEmpty();
        events.Last().ShouldBeOfType<AiDoneEvent>();
    }

    [Fact]
    public async Task A_tool_event_with_a_name_longer_than_40_characters_is_dropped_and_exactly_40_passes()
    {
        Script(Tool(new string('a', 40), "ok"), Tool(new string('a', 41), "ok"));

        Forwarded(await RunAsync(_w.Turn())).ShouldBe([(new string('a', 40), "ok")]);
    }

    [Theory]
    [InlineData("OK")]
    [InlineData("done")]
    [InlineData("")]
    [InlineData("running\n")]
    [InlineData("<script>")]
    public async Task A_tool_event_with_an_unknown_status_is_dropped(string status)
    {
        Script(Tool("search_files", status));

        (await RunAsync(_w.Turn())).OfType<AiToolEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task At_most_twelve_tool_events_are_passed_on_per_turn()
    {
        Script([.. Enumerable.Range(0, 20).Select(i => Tool("search_files", i % 2 == 0 ? "running" : "ok"))]);

        var events = await RunAsync(_w.Turn());

        events.OfType<AiToolEvent>().Count().ShouldBe(12);
        events.Last().ShouldBeOfType<AiDoneEvent>("the turn itself is not harmed by an over-talkative service");
    }

    [Fact]
    public async Task Tool_events_do_not_change_how_the_turn_ends_the_answer_is_saved_as_usual()
    {
        Script(Tool("list_my_folders", "running"), Tool("list_my_folders", "ok"));

        var events = await RunAsync(_w.Turn());

        ((AiDoneEvent)events[^1]).MessageId.ShouldNotBeNull();
        _w.Db.ChatMessages.ShouldHaveSingleItem().Content.ShouldBe("Done.");
        _w.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.ChatMessageAnswered);
    }

    // --- tool events BEFORE meta (the AI service learns the final model only at the first answer token) ---------------------------

    [Fact]
    public async Task Tool_events_may_come_before_the_meta_event_they_are_forwarded_in_order_and_the_turn_row_still_has_the_meta()
    {
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            Tool("search_files", "running"), Tool("search_files", "ok"), ScriptedAiClient.Meta(), new AiTokenEvent("Done."), ScriptedAiClient.Done("tool_used"));

        var events = await RunAsync(_w.Turn());

        events.Select(e => e.GetType().Name).ShouldBe(["AiToolEvent", "AiToolEvent", "AiMetaEvent", "AiTokenEvent", "AiDoneEvent"]);
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        entry.Ai!.Intent.ShouldBe("document_question");
        entry.Ai.Model.ShouldBe("fake-model");
        Recorded(entry).ShouldBe([("search_files", "ok")]);
    }

    [Fact]
    public async Task A_turn_that_fails_after_tool_events_and_before_any_meta_is_audited_with_the_tools_and_no_model()
    {
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(Tool("search_files", "running"), Tool("search_files", "error"), new AiErrorEvent("llm_unavailable", "x"));

        await RunAsync(_w.Turn());

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageFailed);
        entry.Ai!.Model.ShouldBeNull();
        Recorded(entry).ShouldBe([("search_files", "error")]);
    }

    [Fact]
    public async Task A_stream_that_starts_with_a_tool_event_and_is_then_cut_fails_cleanly_with_the_tool_recorded()
    {
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatUnavailableException("cut"), Tool("list_my_folders", "running"));

        await RunAsync(_w.Turn());

        Recorded(_w.Audit.Entries.Single()).ShouldBe([("list_my_folders", "running")]);
    }

    // --- the turn's own audit row -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_turn_row_records_each_tool_with_its_last_status()
    {
        Script(Tool("search_files", "running"), Tool("search_files", "ok"), Tool("get_document_info", "running"), Tool("get_document_info", "denied"));

        await RunAsync(_w.Turn());

        Recorded(_w.Audit.Entries.Single()).ShouldBe([("search_files", "ok"), ("get_document_info", "denied")]);
    }

    [Fact]
    public async Task The_same_tool_called_twice_is_two_entries()
    {
        Script(Tool("search_files", "running"), Tool("search_files", "ok"), Tool("search_files", "running"), Tool("search_files", "error"));

        await RunAsync(_w.Turn());

        Recorded(_w.Audit.Entries.Single()).ShouldBe([("search_files", "ok"), ("search_files", "error")]);
    }

    [Fact]
    public async Task A_call_that_never_finished_is_recorded_as_running()
    {
        Script(Tool("search_files", "running"));

        await RunAsync(_w.Turn());

        Recorded(_w.Audit.Entries.Single()).ShouldBe([("search_files", "running")]);
    }

    [Fact]
    public async Task A_turn_without_tool_events_leaves_the_column_empty()
    {
        Script();

        await RunAsync(_w.Turn());

        _w.Audit.Entries.Single().Ai!.ToolCallsJson.ShouldBeNull();
    }

    [Fact]
    public async Task Events_that_were_dropped_are_not_in_the_turn_row_either()
    {
        Script(Tool("BAD NAME", "ok"), Tool("search_files", "weird"));

        await RunAsync(_w.Turn());

        _w.Audit.Entries.Single().Ai!.ToolCallsJson.ShouldBeNull();
    }

    [Fact]
    public async Task The_turn_row_always_fits_its_column_even_at_twelve_long_names()
    {
        var name = new string('x', 40);
        Script([.. Enumerable.Range(0, 12).Select(_ => Tool(name, "running"))]);

        await RunAsync(_w.Turn());

        var json = _w.Audit.Entries.Single().Ai!.ToolCallsJson!;
        json.Length.ShouldBeLessThanOrEqualTo(1000);
        Should.NotThrow(() => JsonDocument.Parse(json));
    }

    [Fact]
    public async Task Tool_events_seen_before_a_failure_are_still_recorded_on_the_failed_turn()
    {
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Tool("search_files", "running"), Tool("search_files", "error"), new AiErrorEvent("llm_unavailable", "x"));

        await RunAsync(_w.Turn());

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageFailed);
        Recorded(entry).ShouldBe([("search_files", "error")]);
    }

    [Fact]
    public async Task Tool_events_seen_before_the_stream_was_cut_are_recorded_too()
    {
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatUnavailableException("cut"), ScriptedAiClient.Meta(), Tool("search_files", "running"));

        await RunAsync(_w.Turn());

        Recorded(_w.Audit.Entries.Single()).ShouldBe([("search_files", "running")]);
    }

    // --- the token -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_context_token_is_in_no_forwarded_event_and_in_no_audit_field()
    {
        const string token = "ctx.SECRET.value-that-must-never-leak";
        var turn = _w.Turn();
        turn = turn with { Request = turn.Request with { ContextToken = token, AllowedTools = ["search_files"] } };
        _w.Ai.Script = (request, _) =>
        {
            request.ContextToken.ShouldBe(token);
            return ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Tool("search_files", "running"), Tool("search_files", "ok"), new AiTokenEvent("Done."), ScriptedAiClient.Done());
        };

        var events = await RunAsync(turn);

        var everythingSeen = JsonSerializer.Serialize(events.Select(e => (object)e).ToList())
            + JsonSerializer.Serialize(_w.Audit.Entries) + string.Join('|', _w.Db.ChatMessages.Select(m => m.Content));
        everythingSeen.ShouldNotContain(token);
    }
}
