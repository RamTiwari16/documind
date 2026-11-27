using DocuMind.Domain.Contracts.Audit;

namespace DocuMind.Application.Contracts.Audit;

/// <summary>
/// What every module uses to leave an audit record. <see cref="Record"/> only stages the row in the current unit of work;
/// the caller's own <c>SaveChangesAsync</c> commits it together with the change it describes.
/// Details must already be free of secrets and masked for personal data.
/// </summary>
public interface IAuditTrail
{
    void Record(AuditEntry entry);
}

public sealed record AuditEntry(
    string Action,
    AuditOutcome Outcome,
    Guid? UserId = null,
    string? ResourceType = null,
    string? ResourceId = null,
    string? Details = null,
    AuditAiDetails? Ai = null);

public static class AuditActions
{
    public const string LoginSucceeded = "auth.login_succeeded";
    public const string LoginFailed = "auth.login_failed";
    public const string AccountLocked = "auth.account_locked";
    public const string TokenRefreshed = "auth.token_refreshed";
    public const string RefreshFailed = "auth.refresh_failed";
    public const string TokenReuseDetected = "auth.token_reuse_detected";
    public const string Logout = "auth.logout";
    public const string UserCreated = "user.created";
    public const string UserRoleChanged = "user.role_changed";
    public const string FolderCreated = "folder.created";
    public const string FolderPermissionsChanged = "folder.permissions_changed";
    public const string DocumentUploaded = "document.uploaded";
    public const string DocumentDeleted = "document.deleted";
    public const string DocumentReprocessRequested = "document.reprocess_requested";
    public const string DocumentIngested = "document.ingested";
    public const string DocumentIngestionFailed = "document.ingestion_failed";
    public const string ChatMessageAnswered = "chat.message_answered";
    public const string ChatNoRelevantChunks = "chat.no_relevant_chunks";
    public const string ChatMessageRefused = "chat.message_refused";
    public const string ChatMessageFailed = "chat.message_failed";
    public const string ChatMessageAborted = "chat.message_aborted";
    public const string ChatAnswerBlocked = "chat.answer_blocked";
    public const string ChatPermissionLeakBlocked = "chat.permission_leak_blocked";
    public const string ChatDeleted = "chat.deleted";

    /// <summary>A tool call that ran (M6). Written by the tool endpoint itself, one row per call. Details: the tool name only.</summary>
    public const string ToolCalled = "tool.called";

    /// <summary>A tool call that was refused: an unknown tool, a tool outside the caller's role, or too many calls with one token.</summary>
    public const string ToolDenied = "tool.denied";

    /// <summary>A tool call that did not produce a result: bad arguments, a timeout, a fault.</summary>
    public const string ToolFailed = "tool.failed";

    /// <summary>A user deleted one of their memories. Details: the memory id only, never its text (ADR-012).</summary>
    public const string MemoryDeleted = "memory.deleted";
}

/// <summary>Turns by how they ended, in the rows of a period (<c>get_audit_stats</c>).</summary>
public sealed record TurnCounts(int Answered, int Refused, int NoRelevantChunks, int Failed, int Blocked);

/// <summary>How many turns of the period raised a guardrail flag.</summary>
public sealed record FlagCount(string Flag, int Count);

/// <summary>Tool calls of the period: all of them, and per tool name.</summary>
public sealed record ToolCallCounts(int Total, IReadOnlyDictionary<string, int> ByTool);

public sealed record LoginCounts(int Succeeded, int Failed);

/// <summary>
/// Aggregates over the audit rows of a period, for the Admin-only <c>get_audit_stats</c> tool. Counts, sums and an average only: no user, no
/// id, no text.
/// </summary>
public sealed record AuditStatistics(
    DateTimeOffset From,
    DateTimeOffset To,
    TurnCounts Turns,
    long TokensIn,
    long TokensOut,
    int AvgLatencyMs,
    IReadOnlyList<FlagCount> TopFlags,
    ToolCallCounts ToolCalls,
    LoginCounts Logins);

/// <summary>What the tools ask the Audit module: statistics, never rows.</summary>
public interface IAuditStatistics
{
    Task<AuditStatistics> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
