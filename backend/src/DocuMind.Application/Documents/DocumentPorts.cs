using DocuMind.Domain.Common;

namespace DocuMind.Application.Documents;

/// <summary>Where an uploaded file ended up: a path relative to the storage root, its size and the SHA-256 of its bytes.</summary>
public sealed record StoredFile(string StoragePath, long SizeBytes, string Sha256);

/// <summary>File storage for uploads (a shared volume in Docker). The user's file name never reaches it: names are random.</summary>
public interface IFileStorage
{
    /// <summary>
    /// Writes <paramref name="header"/> followed by <paramref name="rest"/> under a random name inside the folder's directory,
    /// counting bytes and hashing as it goes. Stops and removes the partial file when more than <paramref name="maxBytes"/>
    /// arrive, so the cap holds without trusting Content-Length.
    /// </summary>
    Task<Result<StoredFile>> SaveAsync(
        Guid folderId, ReadOnlyMemory<byte> header, Stream rest, long maxBytes, CancellationToken cancellationToken);

    /// <summary>Removes a stored file. Never throws: a file that cannot be removed is logged, not allowed to fail a request.</summary>
    Task DeleteAsync(string storagePath, CancellationToken cancellationToken);
}

public interface IDocumentSettings
{
    long MaxUploadBytes { get; }

    /// <summary>Pending or Processing for this long means nobody is going to answer (the sweeper fails the document).</summary>
    TimeSpan StuckAfter { get; }

    /// <summary>Published outbox rows are kept this long, then purged (they hold the original file name).</summary>
    TimeSpan OutboxRetention { get; }
}

/// <summary>Sends one message to the broker and returns when the broker has confirmed it (or throws).</summary>
public interface IMessagePublisher
{
    Task PublishAsync(string routingKey, string payloadJson, string? correlationId, CancellationToken cancellationToken);
}

/// <summary>Which folder a document is in: what a document-id route needs to find the folder whose access rules apply.</summary>
public interface IDocumentFolderLookup
{
    Task<Guid?> FolderOfAsync(Guid documentId, CancellationToken cancellationToken);
}

public enum IngestionApplyResult
{
    /// <summary>The document changed.</summary>
    Applied,

    /// <summary>Nothing to do: the document is gone, or the event is older than what the document already shows.</summary>
    Ignored,
}

/// <summary>What the worker's answers do to a document (system events: no user is signed in).</summary>
public interface IIngestionResultService
{
    Task<IngestionApplyResult> ApplyIngestedAsync(
        Guid documentId, int chunkCount, IReadOnlyCollection<string> injectionFlags, CancellationToken cancellationToken);

    Task<IngestionApplyResult> ApplyFailedAsync(Guid documentId, string errorCode, CancellationToken cancellationToken);
}
