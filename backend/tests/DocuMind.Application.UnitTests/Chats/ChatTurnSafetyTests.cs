using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Chats;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// Review round 1: a failed save leaves nothing behind for the abort path (code review NIT), the flags the chat adds survive the audit
/// column's truncation (security F8), and an over-long memory or summary from the AI service never reaches the command, whose
/// validator would fail the whole turn (plan N4: such events are ignored).
/// </summary>
public class ChatTurnSafetyTests
{
    private readonly ChatWorld _w = new();

    private static AiMetaEvent DirectMeta(string intent) => new(intent, "none", "direct.v1");

    private async Task<List<AiChatEvent>> RunAsync(ChatTurn turn)
    {
        var started = await _w.Processor().StartAsync(turn, CancellationToken.None);
        var events = new List<AiChatEvent>();
        await foreach (var chatEvent in started.Value)
        {
            events.Add(chatEvent);
        }

        return events;
    }

    // --- a failed save at the end of the turn ----------------------------------------------------------------------------------------

    [Fact]
    public async Task When_the_save_at_the_end_of_a_turn_fails_the_staged_memory_and_summary_are_forgotten_before_the_abort_row_is_saved()
    {
        var (_, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), new AiTokenEvent("Noted."), new AiMemoryEvent("Prefers short answers"),
            new AiSummaryEvent("A summary.", 2), ScriptedAiClient.Done("memory_requested"));
        _w.Db.SaveFailuresOnce.Enqueue(new InvalidOperationException("the database went away"));
        // What a real ChangeTracker.Clear() does here: whatever the failed save had staged is gone, nothing of it was committed.
        _w.Db.OnClearTracker = () => _w.Db.UserMemories.Clear();

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(turn));

        _w.Db.ClearTrackerCalls.ShouldBe(1);
        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(2); // the failed one, then the abort row
        _w.Audit.Entries.Last().Action.ShouldBe(AuditActions.ChatMessageAborted);
    }

    [Fact]
    public async Task A_save_that_works_does_not_clear_the_change_tracker()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), new AiTokenEvent("Noted."), new AiMemoryEvent("Prefers short answers"), ScriptedAiClient.Done());

        await RunAsync(turn);

        _w.Db.ClearTrackerCalls.ShouldBe(0);
        _w.Db.UserMemories.ShouldHaveSingleItem();
    }

    // --- the flags the chat adds are not the ones a truncated column loses -----------------------------------------------------------

    private static string[] ManyLongFlags() => Enumerable.Range(0, 20).Select(i => $"flag_from_the_ai_service_{i:00}_padding_padding").ToArray();

    [Fact]
    public async Task The_memory_saved_flag_comes_first_so_the_500_character_audit_column_cannot_cut_it_off()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), new AiTokenEvent("Noted."), new AiMemoryEvent("Prefers short answers"), ScriptedAiClient.Done(ManyLongFlags()));

        await RunAsync(turn);

        var stored = _w.Audit.Entries.Single().Ai!.GuardrailFlags!;
        stored.Length.ShouldBeGreaterThan(AuditLog.MaxGuardrailFlagsLength); // the column really would cut something
        stored[..AuditLog.MaxGuardrailFlagsLength].ShouldContain("memory_saved");
    }

    [Fact]
    public async Task The_memory_not_saved_flag_survives_the_truncation_too()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), new AiTokenEvent("Noted."), new AiMemoryEvent("my PAN is ABCDE1234F"), ScriptedAiClient.Done(ManyLongFlags()));

        await RunAsync(turn);

        _w.Audit.Entries.Single().Ai!.GuardrailFlags![..AuditLog.MaxGuardrailFlagsLength].ShouldContain("memory_not_saved");
    }

    [Fact]
    public async Task The_allowed_folders_truncated_flag_survives_the_truncation_too()
    {
        var turn = _w.Turn() with { AllowedFoldersTruncated = true };
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), new AiTokenEvent("x [1]"), ScriptedAiClient.Done(ManyLongFlags()));

        await RunAsync(turn);

        _w.Audit.Entries.Single().Ai!.GuardrailFlags![..AuditLog.MaxGuardrailFlagsLength].ShouldContain("allowed_folders_truncated");
    }

    // --- over-long memory and summary never fail the turn -----------------------------------------------------------------------------

    [Fact]
    public async Task A_memory_over_500_characters_is_dropped_by_the_processor_and_the_turn_is_answered()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            DirectMeta("memory_update"), new AiTokenEvent("Noted."), new AiMemoryEvent(new string('m', ChatLimits.MaxMemoryEventLength + 1)), ScriptedAiClient.Done());

        var events = await RunAsync(turn);

        events.Last().ShouldBeOfType<AiDoneEvent>();
        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageAnswered);
    }

    [Fact]
    public async Task A_summary_over_4000_characters_is_dropped_by_the_processor_and_the_turn_is_answered()
    {
        var (chat, turn) = _w.TurnWithHistory(8);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), new AiTokenEvent("x [1]"), new AiSummaryEvent(new string('s', Chat.MaxSummaryLength + 1), 2), ScriptedAiClient.Done());

        await RunAsync(turn);

        chat.HistorySummary.ShouldBeNull();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageAnswered);
    }
}
