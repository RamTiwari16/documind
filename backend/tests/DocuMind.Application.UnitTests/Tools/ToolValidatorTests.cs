using DocuMind.Application.Tools;
using DocuMind.Application.UnitTests.TestSupport;

namespace DocuMind.Application.UnitTests.Tools;

/// <summary>Every tool request has its own validator (ADR-006, plan N8); these are the rules, tested without the pipeline.</summary>
public class ToolValidatorTests
{
    private static readonly FakeClock Clock = FakeClock.At2026();

    [Theory]
    [InlineData("leave")]
    [InlineData("a")]
    [InlineData("50%_off")]
    public void A_name_query_of_one_to_100_characters_is_valid(string query)
    {
        new SearchFilesToolQueryValidator().Validate(new SearchFilesToolQuery(query, null)).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void A_name_query_of_exactly_100_characters_is_valid_and_101_is_not()
    {
        var validator = new SearchFilesToolQueryValidator();

        validator.Validate(new SearchFilesToolQuery(new string('a', 100), null)).IsValid.ShouldBeTrue();
        validator.Validate(new SearchFilesToolQuery(new string('a', 101), null)).IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void An_empty_or_blank_name_query_is_invalid(string? query)
    {
        new SearchFilesToolQueryValidator().Validate(new SearchFilesToolQuery(query!, null)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void A_document_id_must_not_be_the_empty_guid()
    {
        new GetDocumentInfoToolQueryValidator().Validate(new GetDocumentInfoToolQuery(Guid.Empty)).IsValid.ShouldBeFalse();
        new SummarizeDocumentToolQueryValidator().Validate(new SummarizeDocumentToolQuery(Guid.Empty)).IsValid.ShouldBeFalse();
        new GetDocumentInfoToolQueryValidator().Validate(new GetDocumentInfoToolQuery(Guid.NewGuid())).IsValid.ShouldBeTrue();
        new SummarizeDocumentToolQueryValidator().Validate(new SummarizeDocumentToolQuery(Guid.NewGuid())).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void list_my_folders_takes_no_input_and_has_a_validator_that_accepts_it()
    {
        new ListMyFoldersToolQueryValidator().Validate(new ListMyFoldersToolQuery()).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void An_audit_range_is_valid_up_to_90_days_and_not_beyond()
    {
        var validator = new GetAuditStatsToolQueryValidator(Clock);
        var to = Clock.UtcNow;

        validator.Validate(new GetAuditStatsToolQuery(null, null)).IsValid.ShouldBeTrue();
        validator.Validate(new GetAuditStatsToolQuery(to.AddDays(-90), to)).IsValid.ShouldBeTrue();
        validator.Validate(new GetAuditStatsToolQuery(to.AddDays(-90).AddSeconds(-1), to)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void An_audit_range_that_ends_before_it_starts_or_is_empty_is_invalid()
    {
        var validator = new GetAuditStatsToolQueryValidator(Clock);
        var now = Clock.UtcNow;

        validator.Validate(new GetAuditStatsToolQuery(now.AddDays(-1), now.AddDays(-2))).IsValid.ShouldBeFalse();
        validator.Validate(new GetAuditStatsToolQuery(now, now)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void A_start_date_alone_is_checked_against_now_so_a_long_range_cannot_hide_behind_a_missing_end()
    {
        var validator = new GetAuditStatsToolQueryValidator(Clock);

        validator.Validate(new GetAuditStatsToolQuery(Clock.UtcNow.AddDays(-91), null)).IsValid.ShouldBeFalse();
        validator.Validate(new GetAuditStatsToolQuery(Clock.UtcNow.AddDays(-30), null)).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void A_date_at_the_edge_of_what_a_date_can_be_is_invalid_not_an_exception()
    {
        var validator = new GetAuditStatsToolQueryValidator(Clock);

        Should.NotThrow(() => validator.Validate(new GetAuditStatsToolQuery(null, DateTimeOffset.MinValue)));
        validator.Validate(new GetAuditStatsToolQuery(null, DateTimeOffset.MinValue)).IsValid.ShouldBeFalse();
        validator.Validate(new GetAuditStatsToolQuery(null, DateTimeOffset.MinValue.AddDays(3))).IsValid.ShouldBeFalse();
        validator.Validate(new GetAuditStatsToolQuery(DateTimeOffset.MaxValue, null)).IsValid.ShouldBeFalse();
        validator.Validate(new GetAuditStatsToolQuery(DateTimeOffset.MinValue, DateTimeOffset.MaxValue)).IsValid.ShouldBeFalse();
        validator.Validate(new GetAuditStatsToolQuery(null, DateTimeOffset.MaxValue)).IsValid.ShouldBeTrue("seven days back from the far future is a real range");
    }

    [Fact]
    public void An_end_date_alone_is_valid_it_looks_back_seven_days()
    {
        new GetAuditStatsToolQueryValidator(Clock).Validate(new GetAuditStatsToolQuery(null, Clock.UtcNow.AddDays(-200))).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void The_execute_command_needs_a_chat_a_token_id_and_a_bounded_name()
    {
        var validator = new ExecuteToolCommandValidator();
        var ok = new ExecuteToolCommand("list_my_folders", null, Guid.NewGuid(), "jti", Clock.UtcNow);

        validator.Validate(ok).IsValid.ShouldBeTrue();
        validator.Validate(ok with { ChatId = Guid.Empty }).IsValid.ShouldBeFalse();
        validator.Validate(ok with { TokenId = "" }).IsValid.ShouldBeFalse();
    }
}
