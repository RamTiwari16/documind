using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Domain.UnitTests.Identity;

public class RoleTests
{
    [Theory]
    [InlineData("Admin", Role.Admin)]
    [InlineData("Manager", Role.Manager)]
    [InlineData("Viewer", Role.Viewer)]
    [InlineData("admin", Role.Admin)]
    [InlineData("VIEWER", Role.Viewer)]
    public void Known_role_names_parse_case_insensitively(string value, Role expected)
    {
        RoleNames.TryParse(value, out var role).ShouldBeTrue();
        role.ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Root")]
    [InlineData("2")]
    [InlineData("Admin,Viewer")]
    [InlineData(" Admin")]
    public void Unknown_numeric_or_padded_values_are_not_roles(string? value)
    {
        RoleNames.TryParse(value, out _).ShouldBeFalse();
    }

    [Fact]
    public void Role_names_round_trip()
    {
        foreach (var role in Enum.GetValues<Role>())
        {
            RoleNames.TryParse(RoleNames.ToName(role), out var parsed).ShouldBeTrue();
            parsed.ShouldBe(role);
        }
    }
}
