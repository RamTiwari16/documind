using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// Acceptance criterion N4 at the handler: a <c>summary</c> event updates <c>HistorySummary</c> and <c>SummarizedMessageCount</c> in
/// the same save as the assistant message and the audit row; a summary over 4,000 characters is ignored; another user's chat is never
/// touched; the audit row stays text-free.
/// </summary>
public class CompleteChatTurnSummaryTests
{
    private const string Answer = "Notice is three months [1].";
    private const int MaxSummaryLength = 4000;

    private readonly ChatWorld _w = new();

    private CompleteChatTurnCommand Command(Chat chat, string? summary, int covers) =>
        new CompleteChatTurnCommand(
            chat.Id,
            ChatTurnOutcome.Answered,
            _w.Clock.UtcNow.AddMilliseconds(-300),
            Answer,
            [],
            "document_question",
            "fake-model",
            "system.v2",
            100,
            10,
            FallbackUsed: false,
            [],
            ErrorCode: null) with
        {
            Summary = summary,
            SummaryCoversMessages = covers,
        };

    private Task<Result<CompletedChatTurn>> Complete(Chat chat, string? summary, int covers) =>
        _w.Complete().Handle(Command(chat, summary, covers), CancellationToken.None);

    [Fact]
    public async Task A_summary_is_stored_with_the_number_of_messages_it_covers()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        await Complete(chat, "The user asked about leave rules.", covers: 4);

        chat.HistorySummary.ShouldBe("The user asked about leave rules.");
        chat.SummarizedMessageCount.ShouldBe(4);
    }

    [Fact]
    public async Task The_summary_the_assistant_message_and_the_audit_row_are_saved_by_one_save()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);
        var before = _w.Db.ChatMessages.Count;

        await Complete(chat, "The user asked about leave rules.", covers: 4);

        _w.Db.SaveCalls.ShouldBe(1);
        _w.Db.ChatMessages.Count.ShouldBe(before + 1);
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_second_summary_replaces_the_text_and_adds_its_cover_to_the_count()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 16);
        chat.ApplySummary("first summary", 4, _w.Clock.UtcNow);

        await Complete(chat, "second summary built from the first", covers: 3);

        chat.HistorySummary.ShouldBe("second summary built from the first");
        chat.SummarizedMessageCount.ShouldBe(7);
    }

    [Fact]
    public async Task A_summary_of_exactly_4000_characters_is_applied()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        await Complete(chat, new string('s', MaxSummaryLength), covers: 4);

        chat.HistorySummary!.Length.ShouldBe(MaxSummaryLength);
        chat.SummarizedMessageCount.ShouldBe(4);
    }

    [Fact]
    public async Task A_summary_over_4000_characters_is_ignored_and_the_turn_is_still_answered_and_audited()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);
        chat.ApplySummary("kept", 2, _w.Clock.UtcNow);

        var result = await _w.Complete().Handle(Command(chat, new string('s', MaxSummaryLength + 1), covers: 4), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        chat.HistorySummary.ShouldBe("kept");
        chat.SummarizedMessageCount.ShouldBe(2);
        _w.Db.ChatMessages.ShouldContain(m => m.Role == ChatRole.Assistant && m.Content == Answer);
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_empty_summary_is_ignored()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        await Complete(chat, "   ", covers: 4);

        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task Without_a_summary_event_the_chat_summary_is_left_alone()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);
        chat.ApplySummary("kept", 4, _w.Clock.UtcNow);

        await Complete(chat, summary: null, covers: 0);

        chat.HistorySummary.ShouldBe("kept");
        chat.SummarizedMessageCount.ShouldBe(4);
    }

    [Fact]
    public async Task A_summary_is_never_applied_to_someone_elses_chat()
    {
        var others = _w.AddChat(owner: Guid.NewGuid());
        _w.AddConversation(others, 8);

        await Complete(others, "A summary the owner never asked for", covers: 4);

        others.HistorySummary.ShouldBeNull();
        others.SummarizedMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_chat_that_was_deleted_meanwhile_does_not_fail_the_turn_because_of_its_summary()
    {
        var gone = Chat.Create(_w.UserId, null, _w.Clock.UtcNow); // never added to the database

        var result = await Complete(gone, "summary of a deleted chat", covers: 2);

        result.IsSuccess.ShouldBeTrue();
        result.Value.MessageId.ShouldBeNull();
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_summary_never_covers_more_messages_than_the_chat_holds()
    {
        // The AI service is trusted, not blindly: a cover count beyond the messages that exist would hide future messages for good.
        var chat = _w.AddChat();
        _w.AddConversation(chat, 3);

        await Complete(chat, "a summary", covers: 999);

        chat.SummarizedMessageCount.ShouldBeLessThanOrEqualTo(_w.Db.ChatMessages.Count(m => m.ChatId == chat.Id));
    }

    [Fact]
    public async Task The_audit_row_never_holds_the_summary_text()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        await Complete(chat, "The user discussed the confidential merger with Asha.", covers: 4);

        var everything = JsonSerializer.Serialize(_w.Audit.Entries);
        everything.ShouldNotContain("merger");
        everything.ShouldNotContain("Asha");
    }

    [Fact]
    public async Task A_memory_and_a_summary_of_one_turn_are_saved_by_the_same_single_save()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        await _w.Complete().Handle(
            Command(chat, "The user asked about leave rules.", covers: 4) with { MemoryText = "Prefers short answers" },
            CancellationToken.None);

        _w.Db.SaveCalls.ShouldBe(1);
        _w.Db.UserMemories.ShouldHaveSingleItem();
        chat.HistorySummary.ShouldBe("The user asked about leave rules.");
        chat.SummarizedMessageCount.ShouldBe(4);
    }
}
