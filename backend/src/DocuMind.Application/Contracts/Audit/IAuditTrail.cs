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
    string? Details = null);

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
}
