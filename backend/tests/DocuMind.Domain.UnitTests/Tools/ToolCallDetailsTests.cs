using DocuMind.Domain.Contracts.Tools;

namespace DocuMind.Domain.UnitTests.Tools;

/// <summary>The details text of a tool-call audit row has one format, written and read through one class.</summary>
public class ToolCallDetailsTests
{
    [Theory]
    [InlineData("search_files", null, "tool=search_files")]
    [InlineData("search_files", "invalid_arguments", "tool=search_files;error=invalid_arguments")]
    [InlineData("unknown", "tool_not_allowed", "tool=unknown;error=tool_not_allowed")]
    public void The_format_is_tool_equals_name_with_an_optional_error(string tool, string? error, string expected)
    {
        ToolCallDetails.Format(tool, error).ShouldBe(expected);
    }

    [Fact]
    public void Every_tool_and_every_error_code_the_endpoint_writes_reads_back_as_the_same_tool()
    {
        string?[] errors = [null, "tool_not_allowed", "invalid_arguments", "tool_call_limit", "tool_timeout", "tool_error", "caller_aborted"];

        string[] tools = [.. ToolCatalog.All, ToolCallDetails.UnknownTool];
        foreach (var tool in tools)
        {
            foreach (var error in errors)
            {
                ToolCallDetails.ToolOf(ToolCallDetails.Format(tool, error)).ShouldBe(tool, $"{tool} / {error}");
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("chat=abc")]
    [InlineData("tool=")]
    [InlineData("tool=Search_Files")]
    [InlineData("tool=search_files;other=1")]
    [InlineData("xtool=search_files")]
    public void Text_that_is_not_in_the_format_has_no_tool(string? details)
    {
        ToolCallDetails.ToolOf(details).ShouldBeNull();
    }
}
