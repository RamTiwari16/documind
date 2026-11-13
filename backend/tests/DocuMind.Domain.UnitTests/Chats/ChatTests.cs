using DocuMind.Domain.Chats;

namespace DocuMind.Domain.UnitTests.Chats;

public class ChatTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.NewGuid();

    [Fact]
    public void A_new_chat_belongs_to_its_creator_and_starts_with_the_default_title()
    {
        var chat = Chat.Create(Owner, null, Now);

        chat.UserId.ShouldBe(Owner);
        chat.Title.ShouldBe(Chat.DefaultTitle);
        chat.CreatedAt.ShouldBe(Now);
        chat.UpdatedAt.ShouldBe(Now);
        chat.HistorySummary.ShouldBeNull();
        chat.Id.ShouldNotBe(Guid.Empty);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t ")]
    public void A_blank_title_means_the_default_title(string title)
    {
        Chat.Create(Owner, title, Now).Title.ShouldBe(Chat.DefaultTitle);
    }

    [Fact]
    public void A_title_the_user_chose_is_kept_on_one_line()
    {
        Chat.Create(Owner, "  Leave   policy\r\n questions ", Now).Title.ShouldBe("Leave policy questions");
    }

    [Fact]
    public void A_title_is_never_longer_than_the_column()
    {
        Chat.Create(Owner, new string('a', 1000), Now).Title.Length.ShouldBe(Chat.MaxTitleLength);
    }

    [Fact]
    public void The_first_question_names_a_chat_that_has_the_default_title()
    {
        var chat = Chat.Create(Owner, null, Now);

        chat.NameAfterFirstQuestion("What is the notice period for resignation?");

        chat.Title.ShouldBe("What is the notice period for resignation?");
    }

    [Fact]
    public void A_chat_somebody_named_keeps_its_name_when_the_first_question_arrives()
    {
        var chat = Chat.Create(Owner, "HR questions", Now);

        chat.NameAfterFirstQuestion("What is the notice period?");

        chat.Title.ShouldBe("HR questions");
    }

    [Fact]
    public void An_automatic_title_is_one_line_of_at_most_60_characters()
    {
        var chat = Chat.Create(Owner, null, Now);

        chat.NameAfterFirstQuestion("First line of the question\nsecond line with a lot more words that go on and on and on and on");

        chat.Title.ShouldNotContain('\n');
        chat.Title.Length.ShouldBeLessThanOrEqualTo(Chat.MaxAutoTitleLength);
        chat.Title.ShouldStartWith("First line of the question second line");
        chat.Title.ShouldEndWith("…");
    }

    [Fact]
    public void A_question_of_exactly_60_characters_is_not_cut()
    {
        var chat = Chat.Create(Owner, null, Now);
        var question = new string('q', Chat.MaxAutoTitleLength);

        chat.NameAfterFirstQuestion(question);

        chat.Title.ShouldBe(question);
    }

    [Fact]
    public void An_automatic_title_is_never_cut_in_the_middle_of_a_surrogate_pair()
    {
        var chat = Chat.Create(Owner, null, Now);

        // 58 letters, then emoji (two UTF-16 characters each): the cut at 59 would land between the halves of the first one.
        chat.NameAfterFirstQuestion(new string('a', 58) + "\U0001F600\U0001F600\U0001F600");

        chat.Title.Length.ShouldBeLessThanOrEqualTo(Chat.MaxAutoTitleLength);
        chat.Title.Any(char.IsHighSurrogate).ShouldBeFalse(); // no lone half of a pair left behind
    }

    [Fact]
    public void A_blank_question_does_not_rename_the_chat()
    {
        var chat = Chat.Create(Owner, null, Now);

        chat.NameAfterFirstQuestion("   \n ");

        chat.Title.ShouldBe(Chat.DefaultTitle);
    }

    [Fact]
    public void Touch_moves_only_the_update_time()
    {
        var chat = Chat.Create(Owner, "Title", Now);
        var later = Now.AddMinutes(5);

        chat.Touch(later);

        chat.UpdatedAt.ShouldBe(later);
        chat.CreatedAt.ShouldBe(Now);
        chat.Title.ShouldBe("Title");
    }
}

public class ChatMessageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void A_user_message_is_only_its_text()
    {
        var chatId = Guid.NewGuid();

        var message = ChatMessage.FromUser(chatId, "What is the notice period?", Now);

        message.ChatId.ShouldBe(chatId);
        message.Role.ShouldBe(ChatRole.User);
        message.Content.ShouldBe("What is the notice period?");
        message.CreatedAt.ShouldBe(Now);
        message.CitationsJson.ShouldBeNull();
        message.Intent.ShouldBeNull();
        message.Model.ShouldBeNull();
        message.TokensIn.ShouldBeNull();
        message.FallbackUsed.ShouldBeFalse();
    }

    [Fact]
    public void An_assistant_message_records_how_it_came_to_be()
    {
        var message = ChatMessage.FromAssistant(
            Guid.NewGuid(), "Three months [1].", """[{"n":1}]""", "document_question", "model-x", "system.v1", 120, 12, true, Now);

        message.Role.ShouldBe(ChatRole.Assistant);
        message.Content.ShouldBe("Three months [1].");
        message.CitationsJson.ShouldBe("""[{"n":1}]""");
        message.Intent.ShouldBe("document_question");
        message.Model.ShouldBe("model-x");
        message.TemplateVersion.ShouldBe("system.v1");
        message.TokensIn.ShouldBe(120);
        message.TokensOut.ShouldBe(12);
        message.FallbackUsed.ShouldBeTrue();
    }

    [Fact]
    public void The_descriptive_fields_are_cut_to_their_columns_so_a_row_always_fits()
    {
        var message = ChatMessage.FromAssistant(
            Guid.NewGuid(), "a", null, new string('i', 500), new string('m', 500), new string('t', 500), null, null, false, Now);

        message.Intent!.Length.ShouldBe(ChatMessage.MaxIntentLength);
        message.Model!.Length.ShouldBe(ChatMessage.MaxModelLength);
        message.TemplateVersion!.Length.ShouldBe(ChatMessage.MaxTemplateVersionLength);
    }
}
