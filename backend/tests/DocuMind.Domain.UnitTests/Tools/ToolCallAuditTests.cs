using System.Text.Json;
using DocuMind.Domain.Tools;

namespace DocuMind.Domain.UnitTests.Tools;

/// <summary>
/// Acceptance criterion N5 and ADR-012/018: the audit records the SHAPE of the arguments (ids and dates kept, a string as its length),
/// never the text that was typed. The test word below must be found nowhere in what is recorded.
/// </summary>
public class ToolCallAuditTests
{
    private const string Distinctive = "Zanzibarquokka";

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void A_string_argument_is_recorded_as_its_length_never_as_its_text()
    {
        var shape = ToolCallAudit.ShapeOf("search_files", Args($$"""{"nameQuery":"{{Distinctive}}"}"""));

        shape.ShouldNotContain(Distinctive);
        JsonDocument.Parse(shape).RootElement.GetProperty("nameQuery").GetInt32().ShouldBe(Distinctive.Length);
    }

    [Fact]
    public void Ids_are_kept_because_an_id_is_not_typed_text()
    {
        var folder = Guid.NewGuid();
        var document = Guid.NewGuid();

        ToolCallAudit.ShapeOf("search_files", Args($$"""{"nameQuery":"x","folderId":"{{folder}}"}""")).ShouldContain(folder.ToString());
        ToolCallAudit.ShapeOf("get_document_info", Args($$"""{"documentId":"{{document}}"}""")).ShouldContain(document.ToString());
    }

    [Fact]
    public void An_id_field_that_is_not_a_guid_is_recorded_as_its_length_so_typed_text_cannot_ride_in_it()
    {
        var shape = ToolCallAudit.ShapeOf("get_document_info", Args($$"""{"documentId":"{{Distinctive}}"}"""));

        shape.ShouldNotContain(Distinctive);
        JsonDocument.Parse(shape).RootElement.GetProperty("documentId").GetInt32().ShouldBe(Distinctive.Length);
    }

    [Fact]
    public void Dates_are_kept_when_they_are_dates_and_a_non_date_is_recorded_as_its_length()
    {
        var kept = ToolCallAudit.ShapeOf("get_audit_stats", Args("""{"from":"2026-11-01","to":"2026-11-08T10:00:00Z"}"""));
        var typed = ToolCallAudit.ShapeOf("get_audit_stats", Args($$"""{"from":"{{Distinctive}}"}"""));

        kept.ShouldContain("2026-11-01");
        kept.ShouldContain("2026-11-08");
        typed.ShouldNotContain(Distinctive);
    }

    [Fact]
    public void A_field_the_tool_does_not_have_is_counted_and_its_name_and_value_are_not_recorded()
    {
        var shape = ToolCallAudit.ShapeOf("search_files", Args($$"""{"nameQuery":"a","{{Distinctive}}":"{{Distinctive}}"}"""));

        shape.ShouldNotContain(Distinctive);
    }

    [Fact]
    public void No_arguments_give_an_empty_shape()
    {
        ToolCallAudit.ShapeOf("list_my_folders", null).ShouldBe("{}");
        ToolCallAudit.ShapeOf("list_my_folders", Args("{}")).ShouldBe("{}");
    }

    [Fact]
    public void Arguments_that_are_not_an_object_leave_no_text_behind()
    {
        var shape = ToolCallAudit.ShapeOf("search_files", Args($"\"{Distinctive}\""));

        shape.ShouldNotContain(Distinctive);
        JsonDocument.Parse(shape).RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
    }

    [Fact]
    public void The_call_is_one_json_array_entry_with_tool_outcome_duration_and_args()
    {
        var json = ToolCallAudit.CallJson("search_files", "ok", 42, """{"nameQuery":12}""");

        var entry = JsonDocument.Parse(json).RootElement.EnumerateArray().Single();
        entry.GetProperty("tool").GetString().ShouldBe("search_files");
        entry.GetProperty("outcome").GetString().ShouldBe("ok");
        entry.GetProperty("ms").GetInt64().ShouldBe(42);
        entry.GetProperty("args").GetProperty("nameQuery").GetInt32().ShouldBe(12);
    }

    [Fact]
    public void A_recorded_call_always_fits_the_audit_column_and_is_valid_json()
    {
        var many = string.Join(',', Enumerable.Range(0, 400).Select(i => $"\"f{i}\":{i}"));

        var json = ToolCallAudit.CallJson("search_files", "ok", 5, "{" + many + "}");

        json.Length.ShouldBeLessThanOrEqualTo(ToolCallAudit.MaxJsonLength);
        Should.NotThrow(() => JsonDocument.Parse(json));
    }

    [Fact]
    public void A_negative_duration_is_recorded_as_zero()
    {
        JsonDocument.Parse(ToolCallAudit.CallJson("search_files", "ok", -5, "{}")).RootElement[0].GetProperty("ms").GetInt64().ShouldBe(0);
    }
}
