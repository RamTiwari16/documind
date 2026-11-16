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

    [Fact]
    public void An_ordinary_row_has_none_of_the_AI_columns()
    {
        var log = AuditLog.Record(Now, null, "auth.logout", AuditOutcome.Success, null, null, null, null);

        log.Intent.ShouldBeNull();
        log.Model.ShouldBeNull();
        log.TemplateVersion.ShouldBeNull();
        log.SourcesJson.ShouldBeNull();
        log.TokensIn.ShouldBeNull();
        log.TokensOut.ShouldBeNull();
        log.LatencyMs.ShouldBeNull();
        log.GuardrailFlags.ShouldBeNull();
    }

    [Fact]
    public void An_AI_row_stores_the_model_template_sources_tokens_latency_and_flags_as_given()
    {
        var ai = new AuditAiDetails(
            "document_question", "model-x", "system.v1", """["3f2c0c3a-0000-4000-8000-000000000001"]""", 120, 12, 840, "no_relevant_chunks,input_injection_suspected");

        var log = AuditLog.Record(Now, Guid.NewGuid(), "chat.message_answered", AuditOutcome.Success, "Chat", "c-1", "corr-1", "chat=c-1;sources=1", ai);

        log.Intent.ShouldBe("document_question");
        log.Model.ShouldBe("model-x");
        log.TemplateVersion.ShouldBe("system.v1");
        log.SourcesJson.ShouldBe("""["3f2c0c3a-0000-4000-8000-000000000001"]""");
        log.TokensIn.ShouldBe(120);
        log.TokensOut.ShouldBe(12);
        log.LatencyMs.ShouldBe(840);
        log.GuardrailFlags.ShouldBe("no_relevant_chunks,input_injection_suspected");
    }

    [Fact]
    public void The_text_columns_of_an_AI_row_are_cut_to_their_size_but_the_sources_JSON_is_never_cut()
    {
        var sources = "[" + string.Join(",", Enumerable.Range(0, 400).Select(_ => $"\"{Guid.NewGuid()}\"")) + "]";

        var log = AuditLog.Record(
            Now, null, "chat.message_answered", AuditOutcome.Success, null, null, null, null,
            new AuditAiDetails(new string('i', 500), new string('m', 500), new string('t', 500), sources, null, null, null, new string('f', 2000)));

        log.Intent!.Length.ShouldBe(AuditLog.MaxIntentLength);
        log.Model!.Length.ShouldBe(AuditLog.MaxModelLength);
        log.TemplateVersion!.Length.ShouldBe(AuditLog.MaxTemplateVersionLength);
        log.GuardrailFlags!.Length.ShouldBe(AuditLog.MaxGuardrailFlagsLength);
        log.SourcesJson.ShouldBe(sources); // a cut JSON array would stop being JSON
    }
}
