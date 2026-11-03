namespace DocuMind.ArchitectureTests;

/// <summary>Proves the module rule can actually fail, using the fixture types under Fixtures/.</summary>
public class ModuleBoundaryRuleTests
{
    private const string FixtureRoot = "DocuMind.ArchitectureTests.Fixtures";
    private static readonly string[] FixtureModules = ["Alpha", "Beta"];

    [Fact]
    public void A_module_referencing_another_modules_internals_is_reported()
    {
        var violations = ModuleBoundaries.FindViolations(typeof(ModuleBoundaryRuleTests).Assembly, FixtureRoot, FixtureModules);

        violations.ShouldContain(name => name.EndsWith("AlphaReachesIntoBeta", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_using_another_modules_contract_namespace_is_allowed()
    {
        var violations = ModuleBoundaries.FindViolations(typeof(ModuleBoundaryRuleTests).Assembly, FixtureRoot, FixtureModules);

        violations.ShouldNotContain(name => name.EndsWith("BetaUsesAlphaContract", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_does_not_conflict_with_itself()
    {
        var violations = ModuleBoundaries.FindViolations(typeof(ModuleBoundaryRuleTests).Assembly, FixtureRoot, FixtureModules);

        violations.ShouldNotContain(name => name.EndsWith("BetaThing", StringComparison.Ordinal));
    }
}
