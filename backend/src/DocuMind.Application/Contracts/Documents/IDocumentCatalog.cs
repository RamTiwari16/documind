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
