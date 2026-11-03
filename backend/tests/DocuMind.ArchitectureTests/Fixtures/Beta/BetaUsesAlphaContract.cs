using DocuMind.ArchitectureTests.Fixtures.Contracts.Alpha;

namespace DocuMind.ArchitectureTests.Fixtures.Beta;

public sealed class BetaUsesAlphaContract(IAlphaApi alpha)
{
    public string Describe() => alpha.Name;
}
