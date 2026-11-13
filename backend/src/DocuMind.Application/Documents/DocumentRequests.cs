using System.Text.Json.Serialization;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.Documents;

/// <summary>
/// What a caller may see of a document. Everyone who can read the folder sees id, name, size, status, chunk count and dates.
/// <see cref="ErrorCode"/> is shown to those who can write to the folder (they can act on it), and
/// <see cref="InjectionFlagged"/> to the Admin only (spec 10); both are absent from the JSON for everybody else.
/// </summary>
public sealed record DocumentSummary(
    Guid Id,
    Guid FolderId,
    string FileName,
    long SizeBytes,
    DocumentStatus Status,
    int ChunkCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? InjectionFlagged { get; init; }

    public static DocumentSummary For(Document document, bool canWrite, Role role) =>
        new(document.Id, document.FolderId, document.FileName, document.SizeBytes, document.Status, document.ChunkCount, document.CreatedAt, document.UpdatedAt)
        {
            ErrorCode = canWrite ? document.ErrorCode : null,
            InjectionFlagged = role == Role.Admin ? document.InjectionFlagged : null,
        };
}

/// <summary>Only Manager and Admin may upload; which folders is decided by the folder grant (and re-checked in the handler).</summary>
[RequiresRole(Role.Admin, Role.Manager)]
public sealed record UploadDocumentCommand(Guid FolderId, string FileName, Stream Content);

[RequiresAuthentication]
public sealed record ListFolderDocumentsQuery(Guid FolderId, int Page = 1, int PageSize = Paging.DefaultPageSize);

[RequiresAuthentication]
public sealed record GetDocumentQuery(Guid DocumentId);

[RequiresRole(Role.Admin, Role.Manager)]
public sealed record DeleteDocumentCommand(Guid DocumentId);

[RequiresRole(Role.Admin, Role.Manager)]
public sealed record ReprocessDocumentCommand(Guid DocumentId);
