using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Documents;

/// <summary>
/// The Documents answers the tools use (M6): metadata of documents in folders the caller may READ, and nothing else. The folders come from
/// the Folders contract on every call (ADR-003), so taking a grant away shows on the very next call. A document in a folder the caller
/// cannot read is exactly as absent as one that does not exist.
/// </summary>
public sealed class ReadableDocuments(IAppDbContext db, IFolderCatalog folders) : IReadableDocuments
{
    public async Task<DocumentSearchPage> SearchAsync(
        Guid userId, Role role, string nameQuery, Guid? folderId, int max, CancellationToken cancellationToken)
    {
        var readable = (await folders.ListReadableAsync(userId, role, cancellationToken)).ToDictionary(f => f.Id);
        var ids = (folderId is { } only ? readable.Keys.Where(id => id == only) : readable.Keys).ToList();
        if (ids.Count == 0 || string.IsNullOrWhiteSpace(nameQuery))
        {
            return new DocumentSearchPage([], 0);
        }

        // Contains is a CHARINDEX (never a LIKE), so % _ and [ in the query are plain characters. Both sides are lower-cased, so the
        // match does not depend on the collation of the database.
        var needle = nameQuery.Trim().ToLowerInvariant();
#pragma warning disable CA1304, CA1311, CA1862 // EF Core translates ToLower() and Contains to LOWER and CHARINDEX; the culture and StringComparison overloads are not translatable.
        var matches = db.Documents.Where(d => ids.Contains(d.FolderId) && d.FileName.ToLower().Contains(needle));
#pragma warning restore CA1304, CA1311, CA1862

        var total = await matches.CountAsync(cancellationToken);
        var page = await matches
            .OrderBy(d => d.FileName)
            .ThenBy(d => d.Id)
            .Take(Math.Max(0, max))
            .ToListAsync(cancellationToken);

        return new DocumentSearchPage(page.Select(d => Describe(d, readable[d.FolderId].Name)).ToList(), total);
    }

    public async Task<ReadableDocument?> FindAsync(Guid userId, Role role, Guid documentId, CancellationToken cancellationToken)
    {
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null)
        {
            return null;
        }

        var folder = (await folders.ListReadableAsync(userId, role, cancellationToken)).FirstOrDefault(f => f.Id == document.FolderId);
        return folder is null ? null : Describe(document, folder.Name);
    }

    private static ReadableDocument Describe(Document document, string folderName) => new(
        document.Id,
        document.FileName,
        document.FolderId,
        folderName,
        document.Status.ToString(),
        document.Status == DocumentStatus.Ready,
        document.SizeBytes,
        document.ChunkCount,
        document.CreatedAt);
}
