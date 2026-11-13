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
}
