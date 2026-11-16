namespace DocuMind.Application.Contracts.Documents;

/// <summary>
/// What other modules (Chat) may ask the Documents module: where documents live. The chat uses it to re-check, on the .NET
/// side, that every document the AI service cited sits in a folder the caller can read (defence in depth, ADR-011).
/// </summary>
public interface IDocumentCatalog
{
    /// <summary>
    /// The folder of each of <paramref name="documentIds"/> that exists AND is ready, keyed by document id. A document that does
    /// not exist, or is still being processed, reprocessed or has failed (its index may hold leftovers), is simply absent: an
    /// answer must not cite what is not a complete, current document.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, Guid>> GetFolderIdsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken);
}
