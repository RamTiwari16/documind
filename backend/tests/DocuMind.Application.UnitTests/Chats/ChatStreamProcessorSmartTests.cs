using System.Runtime.CompilerServices;
using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Memories;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// The smart-turn additions to the processor (M5): the <c>memory</c> and <c>summary</c> events are consumed here and never forwarded
/// (N3), what they save is saved by the one save at the end of a SUCCESSFUL turn only (N3, N4), and the new refusal flags give the
/// Refused outcome (N5). The M3 behaviour is covered by <see cref="ChatStreamProcessorTests"/>.
/// </summary>
public class ChatStreamProcessorSmartTests
{
    private readonly ChatWorld _w = new();

    private static AiTokenEvent Token(string text) => new(text);

    private static AiMetaEvent DirectMeta(string intent) => new(intent, "none", "direct.v1");

    private static string Names(IEnumerable<AiChatEvent> events) => string.Join(",", events.Select(e => e switch
    {
        AiMetaEvent => "meta",
        AiTokenEvent => "token",
        AiCitationsEvent => "citations",
        AiDoneEvent => "done",
        AiErrorEvent => "error",
        AiMemoryEvent => "memory",
        AiSummaryEvent => "summary",
        _ => "?",
    }));

    private async Task<List<AiChatEvent>> RunAsync(ChatTurn turn)
    {
        var started = await _w.Processor().StartAsync(turn, CancellationToken.None);
        var events = new List<AiChatEvent>();
        if (started.IsSuccess)
        {
            await foreach (var chatEvent in started.Value)
            {
                events.Add(chatEvent);
            }
        }

        return events;
    }

    private static List<string> FlagsOf(AuditEntry entry) =>
        (entry.Ai?.GuardrailFlags ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

    // --- N3: the memory event ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_memory_event_is_never_forwarded_to_the_client()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("Prefers short answers"), ScriptedAiClient.Done("memory_requested"));

        var events = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        events.OfType<AiMemoryEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_memory_event_saves_one_memory_with_the_assistant_message_and_the_audit_row_in_one_save()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("Prefers short answers"), ScriptedAiClient.Done("memory_requested"));

        var events = await RunAsync(turn);

        var memory = _w.Db.UserMemories.ShouldHaveSingleItem();
        memory.Text.ShouldBe("Prefers short answers");
        memory.UserId.ShouldBe(_w.UserId);
        var message = _w.Db.ChatMessages.ShouldHaveSingleItem();
        ((AiDoneEvent)events[^1]).MessageId.ShouldBe(message.Id);
        _w.Db.SaveCalls.ShouldBe(1);
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        FlagsOf(entry).ShouldContain("memory_saved");
        FlagsOf(entry).ShouldContain("memory_requested");
    }

    [Fact]
    public async Task A_memory_event_before_the_tokens_works_the_same()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), new AiMemoryEvent("Always answer in Hindi"), Token("Noted."), ScriptedAiClient.Done());

        var events = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        _w.Db.UserMemories.ShouldHaveSingleItem().Text.ShouldBe("Always answer in Hindi");
    }

    [Fact]
    public async Task A_turn_with_no_model_keeps_its_labels_and_stores_them_with_the_message()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(DirectMeta("identity"), Token("You are Asha."), ScriptedAiClient.Done());

        var events = await RunAsync(turn);

        events.OfType<AiMetaEvent>().Single().ShouldBe(new AiMetaEvent("identity", "none", "direct.v1"));
        var message = _w.Db.ChatMessages.Single();
        (message.Intent, message.Model, message.TemplateVersion).ShouldBe(("identity", "none", "direct.v1"));
    }

    [Fact]
    public async Task A_memory_text_the_rules_refuse_is_not_saved_the_answer_stands_and_the_flag_says_so()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("my PAN is ABCDE1234F"), ScriptedAiClient.Done());

        var events = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        _w.Db.UserMemories.ShouldBeEmpty();
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        FlagsOf(entry).ShouldContain("memory_not_saved");
    }

    [Fact]
    public async Task A_memory_text_of_300_characters_is_not_saved()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent(new string('m', 300)), ScriptedAiClient.Done());

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
        FlagsOf(_w.Audit.Entries.Single()).ShouldContain("memory_not_saved");
    }

    [Fact]
    public async Task A_service_that_sends_a_second_memory_event_in_one_turn_still_saves_at_most_one_memory()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("first preference"), new AiMemoryEvent("second preference"), ScriptedAiClient.Done());

        var events = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        _w.Db.UserMemories.Count.ShouldBeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task The_21st_memory_of_a_user_is_refused_by_the_rules_here_even_if_the_service_thought_it_fine()
    {
        for (var i = 0; i < MemoryRules.MaxPerUser; i++)
        {
            _w.AddMemory($"memory {i:00}", minutesAgo: 100 - i);
        }

        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("one too many"), ScriptedAiClient.Done("memory_requested"));

        await RunAsync(turn);

        _w.Db.UserMemories.Count.ShouldBe(MemoryRules.MaxPerUser);
        FlagsOf(_w.Audit.Entries.Single()).ShouldContain("memory_not_saved");
    }

    // --- N3: a turn that does not succeed saves neither --------------------------------------------------------------------------

    [Fact]
    public async Task A_memory_event_followed_by_an_error_event_saves_nothing()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("Prefers short answers"), new AiErrorEvent(AiChatErrorCodes.LlmUnavailable, "down"));

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
    }

    [Fact]
    public async Task A_memory_event_followed_by_a_blocked_answer_saves_nothing()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("leak"), new AiMemoryEvent("Prefers short answers"), new AiErrorEvent(AiChatErrorCodes.CanaryLeaked, "blocked"));

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatAnswerBlocked);
    }

    [Fact]
    public async Task A_memory_event_in_a_stream_that_is_cut_saves_nothing()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(
            new AiChatUnavailableException("cut"), DirectMeta("memory_update"), Token("No"), new AiMemoryEvent("Prefers short answers"));

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
    }

    [Fact]
    public async Task A_memory_event_in_a_stream_that_ends_without_done_saves_nothing()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("Prefers short answers"));

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_memory_event_followed_by_a_citation_the_caller_may_not_read_saves_nothing()
    {
        var hidden = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [hidden] = _w.FolderB });
        var turn = _w.Turn(allowedFolders: [_w.FolderA]);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Secret"), new AiMemoryEvent("Prefers short answers"),
            new AiCitationsEvent([ChatWorld.Cite(hidden)]), ScriptedAiClient.Done());

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatPermissionLeakBlocked);
    }

    [Theory]
    [InlineData("out_of_scope")]
    [InlineData("input_harmful")]
    [InlineData("llm_safety_blocked")]
    public async Task A_memory_event_in_a_refused_turn_saves_nothing(string refusalFlag)
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("out_of_scope"), Token("I cannot help with that."), new AiMemoryEvent("Prefers short answers"), ScriptedAiClient.Done(refusalFlag));

        await RunAsync(turn);

        _w.Db.UserMemories.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_client_that_goes_away_after_a_memory_event_saves_no_memory()
    {
        using var abort = new CancellationTokenSource();
        var turn = _w.Turn();
        _w.Ai.Script = (_, token) => HangAfter([DirectMeta("memory_update"), Token("Noted."), new AiMemoryEvent("Prefers short answers")], token);

        var started = await _w.Processor().StartAsync(turn, abort.Token);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chatEvent in started.Value.WithCancellation(abort.Token))
            {
                if (chatEvent is AiTokenEvent)
                {
                    await abort.CancelAsync();
                }
            }
        });

        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.ChatMessageAborted);
    }

    private static async IAsyncEnumerable<AiChatEvent> HangAfter(AiChatEvent[] events, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chatEvent in events)
        {
            yield return chatEvent;
        }

        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    // --- N4: the summary event ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_summary_event_is_never_forwarded_to_the_client()
    {
        var (_, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Three months [1]."), new AiSummaryEvent("The user asked about leave.", 2), ScriptedAiClient.Done("summary_refreshed"));

        var events = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        events.OfType<AiSummaryEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_summary_event_updates_the_chat_in_the_same_save_as_the_assistant_message_and_the_audit_row()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Three months [1]."), new AiSummaryEvent("The user asked about leave.", 2), ScriptedAiClient.Done("summary_refreshed"));

        await RunAsync(turn);

        chat.HistorySummary.ShouldBe("The user asked about leave.");
        chat.SummarizedMessageCount.ShouldBe(2);
        _w.Db.SaveCalls.ShouldBe(1);
        _w.Db.ChatMessages.ShouldContain(m => m.Role == ChatRole.Assistant && m.Content == "Three months [1].");
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        FlagsOf(entry).ShouldContain("summary_refreshed"); // the AI service's own flag is recorded as it is
    }

    [Fact]
    public async Task A_summary_event_followed_by_an_error_event_changes_nothing()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Three"), new AiSummaryEvent("The user asked about leave.", 2), new AiErrorEvent(AiChatErrorCodes.LlmUnavailable, "down"));

        await RunAsync(turn);

        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_summary_event_in_a_stream_that_ends_without_done_changes_nothing()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("Three"), new AiSummaryEvent("The user asked about leave.", 2));

        await RunAsync(turn);

        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_summary_over_4000_characters_is_ignored_while_the_turn_is_answered_normally()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Three months [1]."), new AiSummaryEvent(new string('s', 4001), 2), ScriptedAiClient.Done());

        var events = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageAnswered);
    }

    [Fact]
    public async Task A_service_that_sends_a_second_summary_event_in_one_turn_has_at_most_one_applied()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("x [1]"), new AiSummaryEvent("first", 2), new AiSummaryEvent("second", 3), ScriptedAiClient.Done());

        await RunAsync(turn);

        chat.SummarizedMessageCount.ShouldBeOneOf(2, 3); // never 5
    }

    [Fact]
    public async Task A_summary_is_applied_to_the_chat_of_the_turn_and_to_no_other_chat()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        var other = _w.AddChat();
        _w.AddConversation(other, 8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("x [1]"), new AiSummaryEvent("The user asked about leave.", 2), ScriptedAiClient.Done());

        await RunAsync(turn);

        chat.HistorySummary.ShouldNotBeNull();
        other.HistorySummary.ShouldBeNull();
        other.SummarizedMessageCount.ShouldBe(0);
    }

    // --- N5: the refusal flags ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("out_of_scope")]
    [InlineData("input_harmful")]
    public async Task The_out_of_scope_and_harmful_flags_give_the_refused_outcome_and_audit_action(string flag)
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(DirectMeta("out_of_scope"), Token("I can only help with your documents."), ScriptedAiClient.Done(flag));

        var events = await RunAsync(turn);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageRefused);
        entry.Action.ShouldBe("chat.message_refused");
        entry.Outcome.ShouldBe(AuditOutcome.Denied);
        FlagsOf(entry).ShouldBe([flag]);
        _w.Db.ChatMessages.Single().Content.ShouldBe("I can only help with your documents.");
        ((AiDoneEvent)events[^1]).GuardrailFlags.ShouldBe([flag]);
    }

    [Theory]
    [InlineData("input_pii_detected", "out_of_scope")]
    [InlineData("input_pii_detected", "input_harmful")]
    [InlineData("no_relevant_chunks", "out_of_scope")]
    [InlineData("input_injection_suspected", "input_harmful")]
    public async Task A_refusal_flag_among_other_flags_still_gives_the_refused_outcome(string other, string refusal)
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(DirectMeta("out_of_scope"), Token("No."), ScriptedAiClient.Done(other, refusal));

        await RunAsync(turn);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageRefused);
        entry.Outcome.ShouldBe(AuditOutcome.Denied);
        FlagsOf(entry).ShouldBe([other, refusal], ignoreOrder: true);
    }

    [Fact]
    public async Task The_model_safety_flag_still_gives_the_refused_outcome()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("No."), ScriptedAiClient.Done(GuardrailFlagNames.Refused));

        await RunAsync(turn);

        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageRefused);
    }

    [Theory]
    [InlineData("input_pii_detected")]
    [InlineData("answer_pii_masked")]
    [InlineData("memory_requested")]
    [InlineData("memory_duplicate")]
    [InlineData("folder_hint_applied")]
    [InlineData("intent_low_confidence")]
    [InlineData("summary_failed")]
    public async Task The_other_flags_of_the_AI_service_are_recorded_and_do_not_change_the_outcome(string flag)
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("Three months [1]."), ScriptedAiClient.Done(flag));

        await RunAsync(turn);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        FlagsOf(entry).ShouldBe([flag]);
    }

    // --- N6: the audit stays free of text -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_whose_question_holds_an_Aadhaar_number_leaves_none_of_its_digits_in_the_audit_row()
    {
        var chat = _w.AddChat();
        var started = await _w.Start().Handle(
            new StartChatTurnCommand(chat.Id, "My Aadhaar number is 2345 6789 0123, what is the leave policy?"), CancellationToken.None);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("Leave is 24 days [1]."), ScriptedAiClient.Done("input_pii_detected"));

        await RunAsync(started.Value);

        var everything = JsonSerializer.Serialize(_w.Audit.Entries);
        everything.ShouldNotContain("2345 6789");
        everything.ShouldNotContain("2345-6789");
        everything.ShouldNotContain("234567890123");
        everything.ShouldNotContain("6789 0123");
        FlagsOf(_w.Audit.Entries.Single()).ShouldBe(["input_pii_detected"]);
    }

    [Fact]
    public async Task A_PAN_in_the_question_or_a_memory_never_reaches_the_audit_row()
    {
        var chat = _w.AddChat();
        var started = await _w.Start().Handle(new StartChatTurnCommand(chat.Id, "Remember that my PAN is ABCDE1234F"), CancellationToken.None);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), Token("I cannot remember personal numbers."), new AiMemoryEvent("my PAN is ABCDE1234F"),
            ScriptedAiClient.Done("input_pii_detected", "memory_rejected_pii"));

        await RunAsync(started.Value);

        _w.Db.UserMemories.ShouldBeEmpty();
        JsonSerializer.Serialize(_w.Audit.Entries).ShouldNotContain("ABCDE1234F");
    }
}
