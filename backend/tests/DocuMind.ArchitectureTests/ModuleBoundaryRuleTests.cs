namespace DocuMind.ArchitectureTests;

/// <summary>
/// Proves the module rule can actually fail, using the fixture types under Fixtures/ (one "layer") and
/// OtherLayerFixtures/ (a second "layer" with the same module names).
/// </summary>
public class ModuleBoundaryRuleTests
{
    private const string FixtureRoot = "DocuMind.ArchitectureTests.Fixtures";
    private const string OtherLayerRoot = "DocuMind.ArchitectureTests.OtherLayerFixtures";
    private static readonly string[] FixtureModules = ["Alpha", "Beta"];
    private static readonly string[] FixtureLayers = [FixtureRoot, OtherLayerRoot];

    private static IReadOnlyList<string> Violations() =>
        ModuleBoundaries.FindViolations(typeof(ModuleBoundaryRuleTests).Assembly, FixtureRoot, FixtureLayers, FixtureModules);

    [Fact]
    public void A_module_referencing_another_modules_internals_in_the_same_layer_is_reported()
    {
        Violations().ShouldContain(name => name.EndsWith("AlphaReachesIntoBeta", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_referencing_another_modules_internals_in_a_different_layer_is_reported()
    {
        Violations().ShouldContain(name => name.EndsWith("AlphaReachesIntoBetaInAnotherLayer", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_using_its_own_module_in_a_different_layer_is_allowed()
    {
        Violations().ShouldNotContain(name => name.EndsWith("AlphaUsesItsOwnOtherLayerEntity", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_using_another_modules_contract_namespace_is_allowed()
    {
        Violations().ShouldNotContain(name => name.EndsWith("BetaUsesAlphaContract", StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_does_not_conflict_with_itself()
    {
        Violations().ShouldNotContain(name => name.EndsWith("BetaThing", StringComparison.Ordinal));
    }
}
