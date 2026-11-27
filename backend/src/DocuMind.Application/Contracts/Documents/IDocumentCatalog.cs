using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Contracts.Documents;

/// <summary>
/// What other modules (Chat) may ask the Documents module: where documents live. The chat uses it to re-check, on the .NET
/// side, that every document the AI service cited sits in a folder the caller can read (defence in depth, ADR-011).
/// </summary>
public interface IDocumentCatalog
{
    /// <summary>
    /// The folder of each of <paramref name="documentIds"/> that exists (in any status), keyed by document id. A document that
    /// does not exist is simply absent from the result.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, Guid>> GetFolderIdsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken);

    /// <summary>
    /// Those of <paramref name="documentIds"/> that exist but are not ready: still pending or processing (a reprocess puts a
    /// ready document back to pending while its old chunks are still searchable) or failed (its index may hold leftovers). An
    /// answer must not cite a document that is not complete and current.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> GetNotReadyIdsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken);
}

/// <summary>
/// A document as the tools may describe it: metadata only. There is deliberately no storage path, no uploader, no hash and no text of the
/// document in it, so no tool result can carry any of those.
/// </summary>
/// <param name="Status">The status name (<c>Pending</c>, <c>Processing</c>, <c>Ready</c>, <c>Failed</c>).</param>
public sealed record ReadableDocument(
    Guid Id,
    string FileName,
    Guid FolderId,
    string FolderName,
    string Status,
    bool IsReady,
    long SizeBytes,
    int ChunkCount,
    DateTimeOffset UploadedAt);

public sealed record DocumentSearchPage(IReadOnlyList<ReadableDocument> Documents, int Total);

/// <summary>
/// What the tools ask the Documents module (M6): documents in folders the caller may READ. A document in a folder the caller cannot read
/// is exactly as absent as one that does not exist.
/// </summary>
public interface IReadableDocuments
{
    /// <summary>
    /// Documents whose name contains <paramref name="nameQuery"/> (case-insensitive; <c>%</c> and <c>_</c> are plain characters), in readable
    /// folders only and, when given, in that folder only (a folder the caller cannot read finds nothing). At most <paramref name="max"/> are
    /// returned, in a stable order; <c>Total</c> counts every match.
    /// </summary>
    Task<DocumentSearchPage> SearchAsync(Guid userId, Role role, string nameQuery, Guid? folderId, int max, CancellationToken cancellationToken);

    /// <summary>The document, or null when it does not exist OR the caller may not read its folder (the same answer for both).</summary>
    Task<ReadableDocument?> FindAsync(Guid userId, Role role, Guid documentId, CancellationToken cancellationToken);
}
