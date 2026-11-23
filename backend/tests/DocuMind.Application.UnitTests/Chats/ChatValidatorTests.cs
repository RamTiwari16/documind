using DocuMind.Application.Chats;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>Acceptance criterion C9 (.NET half): a question is 1 to 2,000 characters; the AI service checks the same after trimming.</summary>
public class ChatValidatorTests
{
    private static readonly Guid ChatId = Guid.NewGuid();

    private static bool Accepts(string content) =>
        new StartChatTurnCommandValidator().Validate(new StartChatTurnCommand(ChatId, content)).IsValid &&
        new SendChatMessageRequestValidator().Validate(new SendChatMessageRequest(ChatId, content)).IsValid;

    [Fact]
    public void A_question_of_exactly_2000_characters_is_accepted()
    {
        Accepts(new string('q', 2000)).ShouldBeTrue();
    }

    [Fact]
    public void A_question_of_2001_characters_is_refused()
    {
        Accepts(new string('q', 2001)).ShouldBeFalse();
    }

    [Fact]
    public void Surrounding_white_space_does_not_count_towards_the_limit()
    {
        Accepts("  " + new string('q', 2000) + "\n").ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t")]
    public void An_empty_question_is_refused(string content)
    {
        Accepts(content).ShouldBeFalse();
    }

    [Theory]
    [InlineData("​")]
    [InlineData("​‍﻿")]
    [InlineData(" ⁠ ­ ")]
    [InlineData("‮")]
    [InlineData("\u0001\u0002")]
    [InlineData("️")]
    [InlineData("ㅤ⠀")]
    [InlineData("")]
    public void A_question_with_nothing_but_invisible_characters_is_refused_here_not_by_the_AI_service(string content)
    {
        Accepts(content).ShouldBeFalse();
    }

    [Theory]
    [InlineData("a​")]
    [InlineData("​x​")]
    [InlineData("क्‍ष")]
    public void A_question_with_a_visible_character_among_invisible_ones_is_accepted(string content)
    {
        Accepts(content).ShouldBeTrue();
    }

    [Fact]
    public void A_question_of_only_invisible_characters_in_the_tag_block_is_refused()
    {
        Accepts(char.ConvertFromUtf32(0xE0041) + char.ConvertFromUtf32(0xE0042)).ShouldBeFalse();
    }

    [Fact]
    public void The_failure_names_the_content_field()
    {
        var result = new SendChatMessageRequestValidator().Validate(new SendChatMessageRequest(ChatId, new string('q', 2001)));

        result.Errors.Select(e => e.PropertyName).ShouldContain("Content");
    }

    [Fact]
    public void An_empty_chat_id_is_refused()
    {
        new SendChatMessageRequestValidator().Validate(new SendChatMessageRequest(Guid.Empty, "hi")).IsValid.ShouldBeFalse();
        new StartChatTurnCommandValidator().Validate(new StartChatTurnCommand(Guid.Empty, "hi")).IsValid.ShouldBeFalse();
        new DeleteChatCommandValidator().Validate(new DeleteChatCommand(Guid.Empty)).IsValid.ShouldBeFalse();
        new GetChatMessagesQueryValidator().Validate(new GetChatMessagesQuery(Guid.Empty)).IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(1, 0)]
    [InlineData(1, 201)]
    [InlineData(1_000_001, 50)]
    public void Paging_outside_its_bounds_is_refused(int page, int pageSize)
    {
        new ListMyChatsQueryValidator().Validate(new ListMyChatsQuery(page, pageSize)).IsValid.ShouldBeFalse();
        new GetChatMessagesQueryValidator().Validate(new GetChatMessagesQuery(ChatId, page, pageSize)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void A_title_longer_than_the_column_is_refused()
    {
        new CreateChatCommandValidator().Validate(new CreateChatCommand(new string('t', 201))).IsValid.ShouldBeFalse();
        new CreateChatCommandValidator().Validate(new CreateChatCommand(new string('t', 200))).IsValid.ShouldBeTrue();
        new CreateChatCommandValidator().Validate(new CreateChatCommand(null)).IsValid.ShouldBeTrue();
    }

    // --- the end of a turn: what the AI service may ask for (memory, summary) is bounded here too ---------------------------------

    private static CompleteChatTurnCommand Completed() =>
        new(
            ChatId,
            ChatTurnOutcome.Answered,
            DateTimeOffset.UnixEpoch,
            "answer",
            [],
            "document_question",
            "fake-model",
            "system.v2",
            1,
            1,
            FallbackUsed: false,
            [],
            ErrorCode: null);

    private static bool Accepts(CompleteChatTurnCommand command) => new CompleteChatTurnCommandValidator().Validate(command).IsValid;

    [Fact]
    public void A_finished_turn_without_a_memory_or_a_summary_is_accepted()
    {
        Accepts(Completed()).ShouldBeTrue();
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public void A_memory_text_is_bounded_but_may_be_longer_than_a_memory_so_the_rules_can_flag_it_instead_of_failing_the_turn(int length, bool valid)
    {
        Accepts(Completed() with { MemoryText = new string('m', length) }).ShouldBe(valid);
    }

    [Theory]
    [InlineData(4000, true)]
    [InlineData(4001, false)]
    public void A_summary_is_bounded_by_what_a_chat_keeps(int length, bool valid)
    {
        Accepts(Completed() with { Summary = new string('s', length), SummaryCoversMessages = 2 }).ShouldBe(valid);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(6, true)]
    public void The_number_of_messages_a_summary_covers_is_not_negative(int covers, bool valid)
    {
        Accepts(Completed() with { Summary = "s", SummaryCoversMessages = covers }).ShouldBe(valid);
    }

    [Theory]
    [InlineData(-1, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(0, 0, true)]
    [InlineData(40, 12, true)]
    public void The_counts_the_turn_started_from_are_not_negative(int summaryBase, int skipped, bool valid)
    {
        Accepts(Completed() with { Summary = "s", SummaryCoversMessages = 1, SummaryBase = summaryBase, SkippedMessages = skipped }).ShouldBe(valid);
    }
}
