using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// Review round 1 (security F7): the AI service counts <c>coversMessages</c> from the first message it was SENT, while the chat counts
/// from the oldest message of all. The turn therefore carries the count it started from and the number of un-summarised messages it
/// did not send (the 20 cap), the summary is applied only if the chat's count is still that base, and the new count is
/// <c>base + skipped + covers</c>. This is NOT protection against concurrent requests (within a request the chat is the same tracked
/// instance; across requests the last writer wins, text and count always written together).
/// </summary>
public class ChatSummaryCountingTests
{
    private readonly ChatWorld _w = new();

    private static AiChatEvent[] Answer(AiSummaryEvent? summary = null) =>
        summary is null
            ? [ScriptedAiClient.Meta(), new AiTokenEvent("x [1]"), ScriptedAiClient.Done()]
            : [ScriptedAiClient.Meta(), new AiTokenEvent("x [1]"), summary, ScriptedAiClient.Done()];

    private async Task RunAsync(ChatTurn turn, params AiChatEvent[] events)
    {
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(events);
        var started = await _w.Processor().StartAsync(turn, CancellationToken.None);
        await foreach (var _ in started.Value)
        {
        }
    }

    // --- start: what the turn remembers -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_records_the_count_it_started_from_and_that_nothing_was_skipped_for_a_short_chat()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 10);
        chat.ApplySummary("summary", 4, _w.Clock.UtcNow);

        var turn = (await _w.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None)).Value;

        turn.SummaryBase.ShouldBe(4);
        turn.SkippedMessages.ShouldBe(0);
    }

    [Fact]
    public async Task A_turn_records_how_many_un_summarised_messages_the_20_cap_left_out()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 30);
        chat.ApplySummary("summary", 4, _w.Clock.UtcNow); // 26 un-summarised, 20 sent, 6 skipped

        var turn = (await _w.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None)).Value;

        turn.Request.History.Messages.Count.ShouldBe(20);
        turn.SummaryBase.ShouldBe(4);
        turn.SkippedMessages.ShouldBe(6);
    }

    [Fact]
    public async Task A_chat_without_a_summary_and_more_than_20_messages_skips_the_oldest_ones()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 25);

        var turn = (await _w.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None)).Value;

        turn.SummaryBase.ShouldBe(0);
        turn.SkippedMessages.ShouldBe(5);
    }

    // --- complete: the new count ----------------------------------------------------------------------------------------------------

    private (Chat Chat, ChatTurn Turn) LongChat(int messages, int summarised, int skipped)
    {
        var chat = _w.AddChat();
        var all = _w.AddConversation(chat, messages);
        if (summarised > 0)
        {
            chat.ApplySummary("old summary", summarised, _w.Clock.UtcNow);
        }

        var sent = all.Skip(summarised + skipped).Select(m => new AiChatHistoryMessage(m.Role == ChatRole.User ? "user" : "assistant", m.Content)).ToList();
        var request = _w.Turn(chat).Request with { History = new AiChatHistory("old summary", sent) };
        return (chat, new ChatTurn(chat.Id, _w.Clock.UtcNow, request, AllowedFoldersTruncated: false, SummaryBase: summarised, SkippedMessages: skipped));
    }

    [Fact]
    public async Task The_new_count_is_the_base_plus_the_skipped_messages_plus_what_the_summary_covers()
    {
        var (chat, turn) = LongChat(messages: 30, summarised: 4, skipped: 6); // 20 sent

        await RunAsync(turn, Answer(new AiSummaryEvent("new summary", 14))); // 4 + 6 + 14 = 24 (the last 6 stay live)

        chat.HistorySummary.ShouldBe("new summary");
        chat.SummarizedMessageCount.ShouldBe(24);
    }

    [Fact]
    public async Task Without_skipped_messages_the_new_count_is_the_base_plus_what_the_summary_covers()
    {
        var (chat, turn) = LongChat(messages: 16, summarised: 4, skipped: 0);

        await RunAsync(turn, Answer(new AiSummaryEvent("new summary", 6)));

        chat.SummarizedMessageCount.ShouldBe(10);
    }

    [Fact]
    public async Task A_summary_whose_base_differs_from_the_chats_current_count_is_ignored()
    {
        // A command built from a base that is not the chat's count (here the chat is at 7, the turn says it started from 4).
        var (chat, turn) = LongChat(messages: 16, summarised: 4, skipped: 0);
        chat.ApplySummary("the summary the chat already has", 3, _w.Clock.UtcNow);

        await RunAsync(turn, Answer(new AiSummaryEvent("this turn's summary", 6)));

        chat.HistorySummary.ShouldBe("the summary the chat already has");
        chat.SummarizedMessageCount.ShouldBe(7);
        _w.Db.ChatMessages.ShouldContain(m => m.Role == ChatRole.Assistant); // the answer itself is still saved
        _w.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.ChatMessageAnswered);
    }

    [Fact]
    public async Task The_summary_never_marks_the_live_window_of_6_messages_as_covered()
    {
        var (chat, turn) = LongChat(messages: 8, summarised: 0, skipped: 0); // 8 sent: at most 2 may be covered

        await RunAsync(turn, Answer(new AiSummaryEvent("new summary", 5)));

        chat.SummarizedMessageCount.ShouldBe(2);
    }

    [Fact]
    public async Task A_history_of_6_or_fewer_messages_cannot_be_summarised()
    {
        var (chat, turn) = LongChat(messages: 6, summarised: 0, skipped: 0);

        await RunAsync(turn, Answer(new AiSummaryEvent("new summary", 1)));

        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_summary_that_would_count_more_messages_than_the_chat_holds_is_ignored()
    {
        var (chat, turn) = LongChat(messages: 8, summarised: 0, skipped: 0);
        // The turn claims 30 messages were skipped, but the chat only holds 8: base + skipped + covers cannot be real.
        turn = turn with { SkippedMessages = 30 };

        await RunAsync(turn, Answer(new AiSummaryEvent("new summary", 2)));

        chat.SummarizedMessageCount.ShouldBe(0);
    }
}
