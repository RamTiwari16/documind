namespace DocuMind.Application.Contracts.Memories;

/// <summary>One memory as the chat needs it for the AI request: the id and the text, never the owner or the time.</summary>
public sealed record UserMemoryInfo(Guid Id, string Text);

/// <summary>What happened to a memory the AI service asked to save.</summary>
public enum MemoryStageResult
{
    /// <summary>Staged in the unit of work: it is stored when the caller saves.</summary>
    Saved,

    /// <summary>The user already has the same text (compared without regard to case or surrounding spaces).</summary>
    Duplicate,

    /// <summary>The user already has the most memories they may keep.</summary>
    LimitReached,

    /// <summary>Blank, too long, or it holds personal data. Nothing was staged.</summary>
    Rejected,
}

/// <summary>
/// The only way another module (the chat) reaches the Memories module (ADR-017). It reads and stages memories of ONE user, the one
/// the caller names from the validated token; there is no way to ask for somebody else's by anything but that id.
/// </summary>
public interface IUserMemories
{
    /// <summary>The user's memories as the assistant uses them: oldest first, at most <c>MemoryRules.MaxPerUser</c> (a race can leave one more row; it is not used). Never null.</summary>
    Task<IReadOnlyList<UserMemoryInfo>> ListAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Applies the memory rules (length, personal data, duplicates, the limit per user) and, if they pass, ADDS the memory to the unit
    /// of work. It never saves: the caller's own <c>SaveChanges</c> commits it together with the change it belongs to (the answer and
    /// its audit row), so a turn that fails leaves no memory behind.
    /// </summary>
    Task<MemoryStageResult> StageAsync(Guid userId, string text, CancellationToken cancellationToken);
}
