using DocuMind.Domain.Chats;

namespace DocuMind.Domain.UnitTests.Chats;

/// <summary>
/// Acceptance criterion N4 (domain half): a chat keeps a summary of its older messages and counts how many it covers
/// (the oldest N messages, ordered by CreatedAt then Id).
/// </summary>
public class ChatSummaryTests
{
    private const int MaxSummaryLength = 4000;

    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 30, 0, TimeSpan.Zero);

    private static Chat NewChat() => Chat.Create(Guid.NewGuid(), null, Now);

    [Fact]
    public void A_new_chat_has_no_summary_and_has_summarised_no_messages()
    {
        var chat = NewChat();

        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
    }

    [Fact]
    public void Applying_a_summary_stores_the_text_and_the_number_of_messages_it_covers()
    {
        var chat = NewChat();

        chat.ApplySummary("The user asked about leave rules.", 4, Now.AddMinutes(1));

        chat.HistorySummary.ShouldBe("The user asked about leave rules.");
        chat.SummarizedMessageCount.ShouldBe(4);
    }

    [Fact]
    public void A_later_summary_replaces_the_text_and_adds_to_the_count()
    {
        var chat = NewChat();
        chat.ApplySummary("first", 4, Now);

        chat.ApplySummary("second, built from the first and the next messages", 3, Now.AddMinutes(5));

        chat.HistorySummary.ShouldBe("second, built from the first and the next messages");
        chat.SummarizedMessageCount.ShouldBe(7);
    }

    [Fact]
    public void A_summary_of_exactly_4000_characters_is_accepted()
    {
        var chat = NewChat();

        chat.ApplySummary(new string('s', MaxSummaryLength), 2, Now);

        chat.HistorySummary!.Length.ShouldBe(MaxSummaryLength);
        chat.SummarizedMessageCount.ShouldBe(2);
    }

    [Fact]
    public void A_summary_over_4000_characters_is_ignored_and_changes_nothing()
    {
        var chat = NewChat();
        chat.ApplySummary("kept", 3, Now);

        chat.ApplySummary(new string('s', MaxSummaryLength + 1), 5, Now.AddMinutes(1));

        chat.HistorySummary.ShouldBe("kept");
        chat.SummarizedMessageCount.ShouldBe(3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_summary_is_ignored_and_changes_nothing(string text)
    {
        var chat = NewChat();
        chat.ApplySummary("kept", 3, Now);

        chat.ApplySummary(text, 5, Now.AddMinutes(1));

        chat.HistorySummary.ShouldBe("kept");
        chat.SummarizedMessageCount.ShouldBe(3);
    }

    [Fact]
    public void An_ignored_summary_leaves_a_new_chat_without_a_summary()
    {
        var chat = NewChat();

        chat.ApplySummary(string.Empty, 4, Now);

        chat.HistorySummary.ShouldBeNull();
        chat.SummarizedMessageCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-50)]
    [InlineData(int.MinValue)]
    public void The_count_of_summarised_messages_is_never_negative(int covers)
    {
        var chat = NewChat();

        chat.ApplySummary("a summary", covers, Now);

        chat.SummarizedMessageCount.ShouldBeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public void A_negative_cover_never_pushes_a_chat_that_already_has_a_count_below_zero()
    {
        var chat = NewChat();
        chat.ApplySummary("first", 2, Now);

        chat.ApplySummary("second", -10, Now);

        chat.SummarizedMessageCount.ShouldBeGreaterThanOrEqualTo(0);
    }
}
