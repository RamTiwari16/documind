using DocuMind.ArchitectureTests.OtherLayerFixtures.Beta;

namespace DocuMind.ArchitectureTests.Fixtures.Alpha;

public static class AlphaReachesIntoBetaInAnotherLayer
{
    public static string Describe() => new BetaEntity().Name;
}
