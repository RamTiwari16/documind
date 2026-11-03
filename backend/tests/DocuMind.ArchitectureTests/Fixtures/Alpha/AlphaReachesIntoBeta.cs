using DocuMind.ArchitectureTests.Fixtures.Beta;

namespace DocuMind.ArchitectureTests.Fixtures.Alpha;

public static class AlphaReachesIntoBeta
{
    public static string Describe() => new BetaThing().Name;
}
