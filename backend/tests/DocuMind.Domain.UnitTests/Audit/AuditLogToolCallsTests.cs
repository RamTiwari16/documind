using DocuMind.Domain.Audit;
using DocuMind.Domain.Contracts.Audit;

namespace DocuMind.Domain.UnitTests.Audit;

/// <summary>Acceptance criterion N5: the audit row has a <c>ToolCallsJson</c> column (nvarchar(1000)) that is never cut into invalid JSON.</summary>
public class AuditLogToolCallsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private static AuditLog Row(AuditAiDetails? ai) =>
        AuditLog.Record(Now, Guid.NewGuid(), "tool.called", AuditOutcome.Success, "Chat", Guid.NewGuid().ToString(), "corr", "tool=search_files", ai);

    [Fact]
    public void A_row_without_tool_calls_has_none()
    {
        Row(null).ToolCallsJson.ShouldBeNull();
        Row(new AuditAiDetails(Intent: "file_lookup")).ToolCallsJson.ShouldBeNull();
    }

    [Fact]
    public void The_tool_calls_of_a_row_are_stored_as_given()
    {
        const string json = """[{"tool":"search_files","outcome":"ok","ms":12,"args":{"nameQuery":9}}]""";

        Row(new AuditAiDetails(ToolCallsJson: json)).ToolCallsJson.ShouldBe(json);
    }

    [Fact]
    public void A_tool_calls_value_that_does_not_fit_the_column_is_dropped_rather_than_cut_into_broken_json()
    {
        var tooLong = "[" + new string('1', AuditLog.MaxToolCallsJsonLength) + "]";

        Row(new AuditAiDetails(ToolCallsJson: tooLong)).ToolCallsJson.ShouldBeNull();
    }

    [Fact]
    public void The_column_limit_is_one_thousand_characters()
    {
        AuditLog.MaxToolCallsJsonLength.ShouldBe(1000);
    }
}
