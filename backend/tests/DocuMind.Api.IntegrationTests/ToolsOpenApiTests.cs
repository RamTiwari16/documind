using System.Text.Json.Nodes;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// M6 plan N8: the internal tool route is NOT in the public API contract (it is for the AI service only and is never proxied to a
/// browser), and the one change to the public contract is that an audit item can carry its tool calls.
/// </summary>
public class ToolsOpenApiTests(OpenApiEnabledFactory enabled) : IClassFixture<OpenApiEnabledFactory>
{
    private async Task<(string Text, JsonNode Document)> LiveAsync()
    {
        using var response = await enabled.NewClient().GetAsync("/openapi/v1.json");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync();
        return (text, JsonNode.Parse(text)!);
    }

    [Fact]
    public async Task The_internal_tool_route_is_not_in_the_public_contract()
    {
        var (_, document) = await LiveAsync();

        document["paths"]!.AsObject().Select(p => p.Key).Where(path => path.Contains("internal", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();
        document["paths"]!.AsObject().Select(p => p.Key).ShouldAllBe(path => path.StartsWith("/api/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_public_contract_says_nothing_about_the_tool_endpoint_its_key_its_token_or_its_scheme()
    {
        var (text, _) = await LiveAsync();

        foreach (var word in new[] { "/internal", "X-Context-Token", "X-Internal-Api-Key", "ToolContext", "tool_not_allowed", "ExecuteTool" })
        {
            text.ShouldNotContain(word, Shouldly.Case.Insensitive);
        }
    }

    [Fact]
    public async Task An_audit_item_can_carry_its_tool_calls_as_an_optional_string()
    {
        var (_, document) = await LiveAsync();

        var property = document["components"]!["schemas"]!["AuditLogItem"]!["properties"]!["toolCallsJson"];

        property.ShouldNotBeNull();
        document["components"]!["schemas"]!["AuditLogItem"]!["required"]?.AsArray().Select(v => v!.GetValue<string>()).ShouldNotContain("toolCallsJson");
    }
}
