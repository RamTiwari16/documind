using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Contracts.Tools;

namespace DocuMind.Domain.UnitTests.Tools;

/// <summary>Acceptance criteria N3 (who may call which tool), N6 (<c>allowedTools</c> by role) and N8 (read-only registry).</summary>
public class ToolCatalogTests
{
    private static readonly string[] AllFive =
        ["list_my_folders", "search_files", "get_document_info", "summarize_document", "get_audit_stats"];

    [Fact]
    public void The_catalog_has_exactly_the_five_read_only_tools_of_the_spec()
    {
        ToolCatalog.All.ShouldBe(AllFive, ignoreOrder: true);
    }

    [Fact]
    public void An_admin_may_use_all_five_tools()
    {
        ToolCatalog.AllowedFor(Role.Admin).ShouldBe(AllFive, ignoreOrder: true);
    }

    [Theory]
    [InlineData(Role.Manager)]
    [InlineData(Role.Viewer)]
    public void A_manager_and_a_viewer_get_the_four_tools_without_the_audit_statistics(Role role)
    {
        ToolCatalog.AllowedFor(role).ShouldBe(AllFive.Where(name => name != "get_audit_stats"), ignoreOrder: true);
    }

    [Theory]
    [InlineData(Role.Manager)]
    [InlineData(Role.Viewer)]
    public void A_manager_and_a_viewer_are_not_allowed_get_audit_stats(Role role)
    {
        ToolCatalog.IsAllowed(role, ToolNames.GetAuditStats).ShouldBeFalse();
    }

    [Theory]
    [InlineData(Role.Admin)]
    [InlineData(Role.Manager)]
    [InlineData(Role.Viewer)]
    public void Every_role_may_use_the_four_ordinary_tools(Role role)
    {
        foreach (var name in new[] { "list_my_folders", "search_files", "get_document_info", "summarize_document" })
        {
            ToolCatalog.IsAllowed(role, name).ShouldBeTrue($"{role} on {name}");
        }
    }

    [Theory]
    [InlineData("delete_document")]
    [InlineData("LIST_MY_FOLDERS")]
    [InlineData(" list_my_folders")]
    [InlineData("list_my_folders ")]
    [InlineData("")]
    [InlineData(null)]
    public void An_unknown_name_is_not_a_tool_for_anybody_and_names_are_exact(string? name)
    {
        ToolCatalog.IsKnown(name).ShouldBeFalse();
        foreach (var role in Enum.GetValues<Role>())
        {
            ToolCatalog.IsAllowed(role, name).ShouldBeFalse();
        }
    }

    [Fact]
    public void An_undefined_role_is_allowed_nothing()
    {
        ToolCatalog.AllowedFor((Role)99).ShouldBeEmpty();
        ToolCatalog.IsAllowed((Role)99, ToolNames.ListMyFolders).ShouldBeFalse();
    }

    [Fact]
    public void Every_tool_name_has_the_shape_the_chat_accepts_on_the_wire()
    {
        // The chat only forwards `tool` events whose name matches ^[a-z_]{1,40}$ (plan N6): a real tool must pass its own filter.
        foreach (var name in ToolCatalog.All)
        {
            System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z_]{1,40}$").ShouldBeTrue(name);
        }
    }

    [Fact]
    public void The_limits_match_the_plan()
    {
        ToolLimits.MaxFolders.ShouldBe(50);
        ToolLimits.MaxSearchResults.ShouldBe(10);
        ToolLimits.MaxTopFlags.ShouldBe(10);
        ToolLimits.MaxNameQuery.ShouldBe(100);
        ToolLimits.MaxArgumentBytes.ShouldBe(4096);
        ToolLimits.MaxAuditRangeDays.ShouldBe(90);
        ToolLimits.DefaultAuditRangeDays.ShouldBe(7);
        ToolLimits.MaxContextTokenSeconds.ShouldBe(120);
    }
}
