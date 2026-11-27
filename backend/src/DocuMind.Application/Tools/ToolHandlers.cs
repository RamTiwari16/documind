using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Tools;

namespace DocuMind.Application.Tools;

// The five tools. Each reads through a read-only contract of another module and nothing else: none of these classes takes the database or
// the audit trail (a structural test fails if one does), so none of them can write. Every one runs behind the guard (role declaration
// and validator, ADR-006), as the second gate after the role table of the catalog.

internal static class ToolText
{
    /// <summary>A string as a tool result carries it: cut to <see cref="ToolLimits.MaxResultString"/> (without splitting a surrogate pair).</summary>
    public static string Cut(string value)
    {
        if (value.Length <= ToolLimits.MaxResultString)
        {
            return value;
        }

        var cut = value[..ToolLimits.MaxResultString];
        return char.IsHighSurrogate(cut[^1]) ? cut[..^1] : cut;
    }
}

public sealed class ListMyFoldersToolHandler(ICurrentUser currentUser, IFolderCatalog folders)
    : IQueryHandler<ListMyFoldersToolQuery, ListMyFoldersResult>
{
    public async Task<Result<ListMyFoldersResult>> Handle(ListMyFoldersToolQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<ListMyFoldersResult>(CommonErrors.NotSignedIn);
        }

        var readable = (await folders.ListReadableAsync(userId, role, cancellationToken))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Id)
            .ToList();

        return new ListMyFoldersResult(
            readable.Take(ToolLimits.MaxFolders).Select(f => new FolderItem(f.Id, ToolText.Cut(f.Name), f.CanWrite)).ToList(),
            readable.Count,
            readable.Count > ToolLimits.MaxFolders);
    }
}

public sealed class SearchFilesToolHandler(ICurrentUser currentUser, IReadableDocuments documents)
    : IQueryHandler<SearchFilesToolQuery, SearchFilesResult>
{
    public async Task<Result<SearchFilesResult>> Handle(SearchFilesToolQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<SearchFilesResult>(CommonErrors.NotSignedIn);
        }

        var page = await documents.SearchAsync(userId, role, query.NameQuery.Trim(), query.FolderId, ToolLimits.MaxSearchResults, cancellationToken);
        var files = page.Documents
            .Take(ToolLimits.MaxSearchResults)
            .Select(d => new FileItem(d.Id, ToolText.Cut(d.FileName), d.FolderId, ToolText.Cut(d.FolderName), d.Status))
            .ToList();

        return new SearchFilesResult(files, page.Total, page.Total > files.Count);
    }
}

public sealed class GetDocumentInfoToolHandler(ICurrentUser currentUser, IReadableDocuments documents)
    : IQueryHandler<GetDocumentInfoToolQuery, DocumentInfoResult>
{
    public async Task<Result<DocumentInfoResult>> Handle(GetDocumentInfoToolQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<DocumentInfoResult>(CommonErrors.NotSignedIn);
        }

        // Missing and unreadable are the same null: the answer cannot tell a caller which of the two it was.
        var document = await documents.FindAsync(userId, role, query.DocumentId, cancellationToken);
        return document is null
            ? new DocumentInfoResult(false)
            : new DocumentInfoResult(
                true,
                document.Id,
                ToolText.Cut(document.FileName),
                document.FolderId,
                ToolText.Cut(document.FolderName),
                document.Status,
                document.SizeBytes,
                document.ChunkCount,
                document.UploadedAt);
    }
}

public sealed class SummarizeDocumentToolHandler(ICurrentUser currentUser, IReadableDocuments documents)
    : IQueryHandler<SummarizeDocumentToolQuery, SummarizeDocumentResult>
{
    public async Task<Result<SummarizeDocumentResult>> Handle(SummarizeDocumentToolQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<SummarizeDocumentResult>(CommonErrors.NotSignedIn);
        }

        // This only AUTHORISES and RESOLVES the document. The AI service reads its chunks afterwards, from the vector store, inside the
        // caller's allowed folders: no document text ever passes through here.
        var document = await documents.FindAsync(userId, role, query.DocumentId, cancellationToken);
        return document is null
            ? new SummarizeDocumentResult(false)
            : new SummarizeDocumentResult(true, document.IsReady, document.Id, ToolText.Cut(document.FileName), document.FolderId);
    }
}

public sealed class GetAuditStatsToolHandler(IAuditStatistics statistics, IClock clock)
    : IQueryHandler<GetAuditStatsToolQuery, AuditStatistics>
{
    public async Task<Result<AuditStatistics>> Handle(GetAuditStatsToolQuery query, CancellationToken cancellationToken)
    {
        // The validator has already refused every range that cannot be resolved; this is the same rule again, never an exception.
        if (!GetAuditStatsRange.TryResolve(query, clock.UtcNow, out var from, out var to))
        {
            return Result.Failure<AuditStatistics>(ToolErrors.InvalidArguments);
        }

        var stats = await statistics.GetAsync(from, to, cancellationToken);

        return stats with { TopFlags = stats.TopFlags.Take(ToolLimits.MaxTopFlags).ToList() };
    }
}
