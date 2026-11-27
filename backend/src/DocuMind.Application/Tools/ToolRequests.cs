using System.Text.Json;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Tools;

/// <summary>
/// One call of <c>POST /internal/tools/{name}</c>, as the endpoint hands it over once the key and the context token have been checked:
/// which tool, the raw arguments, and the chat and the token the call belongs to. WHO is calling (and their CURRENT role) is the signed-in
/// caller, built from the database by the endpoint's authentication, never from the token or the model.
/// </summary>
/// <param name="ToolName">As typed by the AI service. Never trusted, never logged, never audited: an unknown name is recorded as <c>unknown</c>.</param>
/// <param name="Arguments">The <c>arguments</c> object of the body, or null when the body had none.</param>
/// <param name="TokenId">The context token's id (<c>jti</c>), the key of the per-token call cap.</param>
/// <param name="TokenExpiresAt">When the token expires (the cap's counter is forgotten after that).</param>
/// <param name="BodyIsValid">False when the body was not <c>{ "arguments": ... }</c>: the call still counts and is audited, and is refused as invalid arguments.</param>
[RequiresAuthentication]
public sealed record ExecuteToolCommand(
    string ToolName, JsonElement? Arguments, Guid ChatId, string TokenId, DateTimeOffset TokenExpiresAt, bool BodyIsValid = true);

/// <summary>The result of a tool, ready to be written as <c>{ "status": "ok", "result": ... }</c>.</summary>
public sealed record ToolResponse(object Result);

// The five tool requests. Each declares who may run it and has its own validator, so the guard of every handler (ADR-006) is the second
// gate after the role table of the catalog. The only Admin-only tool is get_audit_stats.

[RequiresAuthentication]
public sealed record ListMyFoldersToolQuery;

[RequiresAuthentication]
public sealed record SearchFilesToolQuery(string NameQuery, Guid? FolderId);

[RequiresAuthentication]
public sealed record GetDocumentInfoToolQuery(Guid DocumentId);

[RequiresAuthentication]
public sealed record SummarizeDocumentToolQuery(Guid DocumentId);

[RequiresRole(Role.Admin)]
public sealed record GetAuditStatsToolQuery(DateTimeOffset? From, DateTimeOffset? To);

// The results. Small on purpose: every list is capped and every string cut (ToolLimits), and nothing in them can hold document text, a
// storage path, an uploader or an e-mail (a structural test reads the property names of every one).

public sealed record FolderItem(Guid Id, string Name, bool CanWrite);

public sealed record ListMyFoldersResult(IReadOnlyList<FolderItem> Folders, int Total, bool Truncated);

public sealed record FileItem(Guid DocumentId, string FileName, Guid FolderId, string FolderName, string Status);

public sealed record SearchFilesResult(IReadOnlyList<FileItem> Files, int Total, bool Truncated);

/// <summary><c>{ "found": false }</c> when the document is missing or unreadable (the same answer for both).</summary>
public sealed record DocumentInfoResult(
    bool Found,
    Guid? DocumentId = null,
    string? FileName = null,
    Guid? FolderId = null,
    string? FolderName = null,
    string? Status = null,
    long? SizeBytes = null,
    int? ChunkCount = null,
    DateTimeOffset? UploadedAt = null);

/// <summary>.NET only authorises and resolves the document; the AI service then reads its chunks inside the caller's folders.</summary>
public sealed record SummarizeDocumentResult(bool Found, bool? Ready = null, Guid? DocumentId = null, string? FileName = null, Guid? FolderId = null);
