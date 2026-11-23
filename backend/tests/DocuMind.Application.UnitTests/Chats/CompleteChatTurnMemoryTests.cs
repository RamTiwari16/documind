using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Memories;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// Acceptance criterion N3 at the handler: the end of a turn saves at most one memory in the SAME save as the assistant message and
/// the audit row, only when the turn succeeded, applying the memory rules again (length, count, duplicates, a PII backstop), and
/// records the outcome as a flag of the turn's one audit row, never as text.
/// </summary>
public class CompleteChatTurnMemoryTests
{
    private const string Answer = "Noted. I will keep that in mind.";

    private readonly ChatWorld _w = new();

    private CompleteChatTurnCommand Command(Chat chat, ChatTurnOutcome outcome = ChatTurnOutcome.Answered, string? answer = Answer, params string[] flags) =>
        new(
            chat.Id,
            outcome,
            _w.Clock.UtcNow.AddMilliseconds(-300),
            answer,
            [],
            "memory_update",
            "none",
            "direct.v1",
            0,
            0,
            FallbackUsed: false,
            flags,
            ErrorCode: null);

    private Task<Result<CompletedChatTurn>> Complete(Chat chat, string? memory, ChatTurnOutcome outcome = ChatTurnOutcome.Answered, params string[] flags) =>
        _w.Complete().Handle(Command(chat, outcome, flags: flags) with { MemoryText = memory }, CancellationToken.None);

    private static List<string> FlagsOf(AuditEntry entry) =>
        (entry.Ai?.GuardrailFlags ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

    // --- saved ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_memory_of_an_answered_turn_is_saved_for_the_signed_in_user()
    {
        var chat = _w.AddChat();

        await Complete(chat, "Prefers short answers");

        var memory = _w.Db.UserMemories.ShouldHaveSingleItem();
        memory.Text.ShouldBe("Prefers short answers");
        memory.UserId.ShouldBe(_w.UserId);
        memory.CreatedAt.ShouldBe(_w.Clock.UtcNow);
    }

    [Fact]
    public async Task The_memory_the_assistant_message_and_the_audit_row_are_saved_by_one_save()
    {
        var chat = _w.AddChat();

        var result = await Complete(chat, "Prefers short answers");

        _w.Db.SaveCalls.ShouldBe(1);
        _w.Db.UserMemories.ShouldHaveSingleItem();
        var message = _w.Db.ChatMessages.ShouldHaveSingleItem();
        _w.Audit.Entries.ShouldHaveSingleItem();
        result.Value.MessageId.ShouldBe(message.Id);
    }

    [Fact]
    public async Task The_audit_row_notes_the_saved_memory_as_a_flag_and_no_separate_memory_row_is_written()
    {
        var chat = _w.AddChat();

        await Complete(chat, "Prefers short answers");

        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        FlagsOf(entry).ShouldContain("memory_saved");
        FlagsOf(entry).ShouldNotContain("memory_not_saved");
        _w.Audit.Entries.ShouldNotContain(e => e.Action == "memory.saved");
    }

    [Fact]
    public async Task The_memory_flag_joins_the_flags_the_AI_service_sent()
    {
        var chat = _w.AddChat();

        await Complete(chat, "Prefers short answers", ChatTurnOutcome.Answered, "memory_requested", "input_pii_detected");

        FlagsOf(_w.Audit.Entries.Single()).ShouldBe(["memory_requested", "input_pii_detected", "memory_saved"], ignoreOrder: true);
    }

    [Fact]
    public async Task A_memory_of_exactly_200_characters_is_saved()
    {
        var chat = _w.AddChat();

        await Complete(chat, new string('m', MemoryRules.MaxLength));

        _w.Db.UserMemories.ShouldHaveSingleItem().Text.Length.ShouldBe(MemoryRules.MaxLength);
    }

    [Fact]
    public async Task The_memory_text_is_trimmed_before_it_is_saved()
    {
        var chat = _w.AddChat();

        await Complete(chat, "  Prefers short answers \n");

        _w.Db.UserMemories.ShouldHaveSingleItem().Text.ShouldBe("Prefers short answers");
    }

    [Fact]
    public async Task The_20th_memory_is_still_saved()
    {
        var chat = _w.AddChat();
        for (var i = 0; i < MemoryRules.MaxPerUser - 1; i++)
        {
            _w.AddMemory($"memory {i:00}", minutesAgo: 100 - i);
        }

        await Complete(chat, "the twentieth");

        _w.Db.UserMemories.Count(m => m.UserId == _w.UserId).ShouldBe(MemoryRules.MaxPerUser);
        FlagsOf(_w.Audit.Entries.Single()).ShouldContain("memory_saved");
    }

    // --- not saved -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_21st_memory_is_not_saved_and_the_turn_says_so_in_its_flags()
    {
        var chat = _w.AddChat();
        for (var i = 0; i < MemoryRules.MaxPerUser; i++)
        {
            _w.AddMemory($"memory {i:00}", minutesAgo: 100 - i);
        }

        var result = await Complete(chat, "the twenty-first");

        result.IsSuccess.ShouldBeTrue();
        _w.Db.UserMemories.Count.ShouldBe(MemoryRules.MaxPerUser);
        _w.Db.UserMemories.ShouldNotContain(m => m.Text == "the twenty-first");
        var entry = _w.Audit.Entries.Single();
        FlagsOf(entry).ShouldContain("memory_not_saved");
        FlagsOf(entry).ShouldNotContain("memory_saved");
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered); // the answer itself still stands
        _w.Db.ChatMessages.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Memories_of_other_users_do_not_count_towards_my_limit()
    {
        var chat = _w.AddChat();
        for (var i = 0; i < MemoryRules.MaxPerUser; i++)
        {
            _w.AddMemory($"someone else {i:00}", owner: Guid.NewGuid(), minutesAgo: 100 - i);
        }

        await Complete(chat, "mine");

        _w.Db.UserMemories.ShouldContain(m => m.UserId == _w.UserId && m.Text == "mine");
        FlagsOf(_w.Audit.Entries.Single()).ShouldContain("memory_saved");
    }

    [Theory]
    [InlineData("Prefers short answers")]
    [InlineData("prefers short answers")]
    [InlineData("  PREFERS SHORT ANSWERS  ")]
    public async Task A_duplicate_is_not_saved_again_whatever_its_case_or_spacing(string again)
    {
        var chat = _w.AddChat();
        _w.AddMemory("Prefers short answers");

        await Complete(chat, again);

        _w.Db.UserMemories.ShouldHaveSingleItem();
        var entry = _w.Audit.Entries.Single();
        FlagsOf(entry).ShouldContain("memory_not_saved");
        FlagsOf(entry).ShouldNotContain("memory_saved");
    }

    [Fact]
    public async Task The_same_text_as_another_users_memory_is_not_a_duplicate()
    {
        var chat = _w.AddChat();
        _w.AddMemory("Prefers short answers", owner: Guid.NewGuid());

        await Complete(chat, "Prefers short answers");

        _w.Db.UserMemories.Count(m => m.UserId == _w.UserId).ShouldBe(1);
        FlagsOf(_w.Audit.Entries.Single()).ShouldContain("memory_saved");
    }

    [Theory]
    [InlineData("my email is asha.rao@example.com")]
    [InlineData("call me on +91 98765 43210")]
    [InlineData("my Aadhaar is 2345 6789 0123")]
    [InlineData("my PAN is ABCDE1234F")]
    [InlineData("my pan is abcde1234f")]
    public async Task A_memory_with_personal_data_is_not_saved_but_the_answer_stands(string text)
    {
        var chat = _w.AddChat();

        var result = await Complete(chat, text);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Db.ChatMessages.ShouldHaveSingleItem();
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        FlagsOf(entry).ShouldContain("memory_not_saved");
    }

    [Fact]
    public async Task A_memory_of_201_characters_is_not_saved()
    {
        var chat = _w.AddChat();

        await Complete(chat, new string('m', MemoryRules.MaxLength + 1));

        _w.Db.UserMemories.ShouldBeEmpty();
        FlagsOf(_w.Audit.Entries.Single()).ShouldContain("memory_not_saved");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_memory_is_never_saved(string text)
    {
        var chat = _w.AddChat();

        await Complete(chat, text);

        _w.Db.UserMemories.ShouldBeEmpty();
        _w.Db.ChatMessages.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Without_a_memory_event_no_memory_is_saved_and_no_memory_flag_is_recorded()
    {
        var chat = _w.AddChat();

        await Complete(chat, memory: null, flags: ["input_injection_suspected"]);

        _w.Db.UserMemories.ShouldBeEmpty();
        FlagsOf(_w.Audit.Entries.Single()).ShouldBe(["input_injection_suspected"]);
    }

    [Theory]
    [InlineData(ChatTurnOutcome.Failed)]
    [InlineData(ChatTurnOutcome.Aborted)]
    [InlineData(ChatTurnOutcome.AnswerBlocked)]
    [InlineData(ChatTurnOutcome.PermissionLeakBlocked)]
    [InlineData(ChatTurnOutcome.Refused)]
    public async Task A_turn_that_did_not_succeed_saves_neither_a_memory_nor_a_summary(ChatTurnOutcome outcome)
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        await _w.Complete().Handle(
            Command(chat, outcome) with { MemoryText = "Prefers short answers", Summary = "A summary of the chat.", SummaryCoversMessages = 4 },
            CancellationToken.None);

        _w.Db.UserMemories.ShouldBeEmpty();
        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    // --- text-free audit ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Prefers short answers", "short answers")]
    [InlineData("my PAN is ABCDE1234F", "ABCDE1234F")]
    [InlineData("my Aadhaar is 2345 6789 0123", "2345 6789")]
    [InlineData("my email is asha.rao@example.com", "asha.rao")]
    public async Task The_audit_row_never_holds_the_text_of_a_memory_saved_or_not(string memory, string fragment)
    {
        var chat = _w.AddChat();

        await Complete(chat, memory);

        JsonSerializer.Serialize(_w.Audit.Entries).ShouldNotContain(fragment);
    }

    [Fact]
    public async Task Every_memory_saved_belongs_to_the_signed_in_user_whatever_the_chat_says()
    {
        var chat = _w.AddChat();
        _w.AddMemory("Someone else's", owner: Guid.NewGuid());

        await Complete(chat, "Prefers short answers");

        _w.Db.UserMemories.Where(m => m.Text == "Prefers short answers").ShouldAllBe(m => m.UserId == _w.UserId);
    }
}
