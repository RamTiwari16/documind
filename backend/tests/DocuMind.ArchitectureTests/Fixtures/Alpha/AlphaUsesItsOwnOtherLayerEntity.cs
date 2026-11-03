using DocuMind.ArchitectureTests.OtherLayerFixtures.Alpha;

namespace DocuMind.ArchitectureTests.Fixtures.Alpha;

public static class AlphaUsesItsOwnOtherLayerEntity
{
    public static string Describe() => new AlphaEntity().Name;
}
