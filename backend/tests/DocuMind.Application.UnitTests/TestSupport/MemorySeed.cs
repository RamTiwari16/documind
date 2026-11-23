using DocuMind.Domain.Memories;

namespace DocuMind.Application.UnitTests.TestSupport;

/// <summary>
/// The one place where the tests build a stored memory directly (bypassing the per-user limit and the duplicate check), so a change
/// to the factory's shape is a one-line fix here.
/// </summary>
internal static class MemorySeed
{
    public static UserMemory Make(Guid owner, string text, DateTimeOffset createdAt) => UserMemory.Create(owner, text, createdAt).Value;
}
