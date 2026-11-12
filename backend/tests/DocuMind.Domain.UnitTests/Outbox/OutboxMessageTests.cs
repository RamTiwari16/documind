using DocuMind.Domain.Outbox;

namespace DocuMind.Domain.UnitTests.Outbox;

/// <summary>A3, A4: a message to publish, written in the same transaction as the change it announces.</summary>
public class OutboxMessageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private static OutboxMessage New() => OutboxMessage.Create("document.uploaded", """{"documentId":"x"}""", Now);

    [Fact]
    public void A_new_message_is_unprocessed_and_due_immediately()
    {
        var message = New();

        message.Id.ShouldNotBe(Guid.Empty);
        message.Type.ShouldBe("document.uploaded");
        message.PayloadJson.ShouldBe("""{"documentId":"x"}""");
        message.OccurredAt.ShouldBe(Now);
        message.ProcessedAt.ShouldBeNull();
        message.Attempts.ShouldBe(0);
        message.LastError.ShouldBeNull();
        message.IsDue(Now).ShouldBeTrue();
    }

    [Theory]
    [InlineData("", "{}")]
    [InlineData("  ", "{}")]
    [InlineData("document.uploaded", "")]
    public void A_message_needs_a_type_and_a_payload(string type, string payload)
    {
        Should.Throw<ArgumentException>(() => OutboxMessage.Create(type, payload, Now));
    }

    [Fact]
    public void A_processed_message_is_no_longer_due()
    {
        var message = New();

        message.MarkProcessed(Now.AddSeconds(1));

        message.ProcessedAt.ShouldBe(Now.AddSeconds(1));
        message.IsDue(Now.AddDays(1)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(8, 256)]
    [InlineData(9, 300)]
    [InlineData(20, 300)]
    public void Each_failure_waits_twice_as_long_up_to_five_minutes(int failures, int expectedSeconds)
    {
        var message = New();

        for (var i = 0; i < failures; i++)
        {
            message.RecordFailure("broker down", Now);
        }

        message.Attempts.ShouldBe(failures);
        message.IsDue(Now.AddSeconds(expectedSeconds - 1)).ShouldBeFalse();
        message.IsDue(Now.AddSeconds(expectedSeconds)).ShouldBeTrue();
    }

    [Fact]
    public void The_last_error_is_kept_but_capped()
    {
        var message = New();

        message.RecordFailure(new string('e', 2000), Now);

        message.LastError!.Length.ShouldBe(OutboxMessage.MaxErrorLength);
    }
}
