using DocuMind.Domain.Audit;
using DocuMind.Domain.Contracts.Audit;

namespace DocuMind.Domain.UnitTests.Audit;

public class AuditLogTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Record_stores_the_event_exactly_as_given()
    {
        var user = Guid.NewGuid();

        var log = AuditLog.Record(Now, user, "auth.login_succeeded", AuditOutcome.Success, "User", user.ToString(), "corr-1", "ok");

        log.OccurredAt.ShouldBe(Now);
        log.UserId.ShouldBe(user);
        log.Action.ShouldBe("auth.login_succeeded");
        log.Outcome.ShouldBe(AuditOutcome.Success);
        log.ResourceType.ShouldBe("User");
        log.ResourceId.ShouldBe(user.ToString());
        log.CorrelationId.ShouldBe("corr-1");
        log.Details.ShouldBe("ok");
        log.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public void Record_allows_an_anonymous_actor()
    {
        AuditLog.Record(Now, null, "auth.login_failed", AuditOutcome.Failure, null, null, null, null).UserId.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Record_requires_an_action(string? action)
    {
        Should.Throw<ArgumentException>(() => AuditLog.Record(Now, null, action!, AuditOutcome.Success, null, null, null, null));
    }

    [Fact]
    public void Record_truncates_free_text_so_a_row_always_fits_its_columns()
    {
        var log = AuditLog.Record(
            Now, null, new string('a', 500), AuditOutcome.Failure,
            new string('b', 500), new string('c', 500), new string('d', 500), new string('e', 9000));

        log.Action.Length.ShouldBe(AuditLog.MaxActionLength);
        log.ResourceType!.Length.ShouldBe(AuditLog.MaxResourceTypeLength);
        log.ResourceId!.Length.ShouldBe(AuditLog.MaxResourceIdLength);
        log.CorrelationId!.Length.ShouldBe(AuditLog.MaxCorrelationIdLength);
        log.Details!.Length.ShouldBe(AuditLog.MaxDetailsLength);
    }
}
