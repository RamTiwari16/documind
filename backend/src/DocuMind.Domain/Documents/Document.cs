using System.Text.RegularExpressions;
using DocuMind.Domain.Common;

namespace DocuMind.Domain.Documents;

public static partial class DocumentErrors
{
    public static readonly Error NameRequired = Error.Validation("Document.NameRequired", "The file needs a name.");

    public static readonly Error NotPdf = Error.Validation("Document.NotPdf", "Only PDF files are accepted.");

    public static readonly Error NameTooLong =
        Error.Validation("Document.NameTooLong", $"A file name can have at most {Document.MaxFileNameLength} characters.");

    public static readonly Error Empty = Error.Validation("Document.Empty", "The file is empty.");

    public static readonly Error StoragePathRequired = Error.Validation("Document.StoragePathRequired", "The document has no stored file.");

    public static readonly Error InvalidHash = Error.Validation("Document.InvalidHash", "The content hash must be 64 hexadecimal characters.");

    public static readonly Error NotFound = Error.NotFound("Document.NotFound", "The document was not found.");

    public static Error TooLarge(long maxBytes) =>
        Error.PayloadTooLarge("Document.TooLarge", $"The file is larger than the allowed {maxBytes / (1024 * 1024)} MB.");

    public static readonly Error AlreadyProcessing =
        Error.Conflict("Document.AlreadyProcessing", "The document is still being processed. Try again when it is Ready or Failed.");
}

/// <summary>
/// One uploaded file and where it is in ingestion. The file itself lives in storage under <see cref="StoragePath"/>
/// (a random name); <see cref="FileName"/> is only the label people see.
/// </summary>
public sealed partial class Document
{
    public const int MaxFileNameLength = 255;
    public const int MaxStoragePathLength = 260;
    public const int MaxErrorCodeLength = 100;

    private Document()
    {
    }

    public Guid Id { get; private set; }

    public Guid FolderId { get; private set; }

    public string FileName { get; private set; } = string.Empty;

    public string StoragePath { get; private set; } = string.Empty;

    public long SizeBytes { get; private set; }

    /// <summary>SHA-256 of the stored bytes, lower-case hex. The worker recomputes it before reading the file.</summary>
    public string ContentHash { get; private set; } = string.Empty;

    public DocumentStatus Status { get; private set; }

    public string? ErrorCode { get; private set; }

    public int ChunkCount { get; private set; }

    /// <summary>The ingestion scan found instruction-like text. Shown to the Admin only (spec 10).</summary>
    public bool InjectionFlagged { get; private set; }

    public Guid UploadedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Result<Document> Create(
        Guid folderId, string? fileName, string? storagePath, long sizeBytes, string? contentHash, Guid uploadedBy, DateTimeOffset now)
    {
        var name = DocumentFileName.Normalize(fileName);
        if (name.IsFailure)
        {
            return Result.Failure<Document>(name.Error);
        }

        if (string.IsNullOrWhiteSpace(storagePath) || storagePath.Length > MaxStoragePathLength)
        {
            return Result.Failure<Document>(DocumentErrors.StoragePathRequired);
        }

        if (sizeBytes <= 0)
        {
            return Result.Failure<Document>(DocumentErrors.Empty);
        }

        if (contentHash is null || !Sha256Hex().IsMatch(contentHash))
        {
            return Result.Failure<Document>(DocumentErrors.InvalidHash);
        }

        return new Document
        {
            Id = Guid.NewGuid(),
            FolderId = folderId,
            FileName = name.Value,
            StoragePath = storagePath,
            SizeBytes = sizeBytes,
            ContentHash = contentHash.ToLowerInvariant(),
            Status = DocumentStatus.Pending,
            UploadedBy = uploadedBy,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>The upload message reached the broker. Only a waiting document moves: a late call never moves one backwards.</summary>
    public void MarkProcessing(DateTimeOffset now)
    {
        if (Status != DocumentStatus.Pending)
        {
            return;
        }

        Status = DocumentStatus.Processing;
        UpdatedAt = now;
    }

    /// <summary>The worker stored the chunks. Applies from any status: success is the truth about the index, whatever came before.</summary>
    public void MarkReady(int chunkCount, bool injectionFlagged, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkCount);

        Status = DocumentStatus.Ready;
        ChunkCount = chunkCount;
        InjectionFlagged = injectionFlagged;
        ErrorCode = null;
        UpdatedAt = now;
    }

    /// <summary>
    /// The worker gave up. Applies only while the document is waiting or processing, so a late failure from an older run
    /// cannot overwrite a newer success. Returns whether it applied.
    /// </summary>
    public bool MarkFailed(string errorCode, DateTimeOffset now)
    {
        if (Status is not (DocumentStatus.Pending or DocumentStatus.Processing))
        {
            return false;
        }

        Status = DocumentStatus.Failed;
        ErrorCode = errorCode.Length > MaxErrorCodeLength ? errorCode[..MaxErrorCodeLength] : errorCode;
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// Ingest it again (a failed document, or a changed worker). Not while a run is in progress. The chunk count and flag keep
    /// describing what is searchable now until the new result replaces them.
    /// </summary>
    public Result RequestReprocess(DateTimeOffset now)
    {
        if (Status is not (DocumentStatus.Ready or DocumentStatus.Failed))
        {
            return Result.Failure(DocumentErrors.AlreadyProcessing);
        }

        Status = DocumentStatus.Pending;
        ErrorCode = null;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Waiting or processing for longer than <paramref name="after"/>: nobody is going to answer.</summary>
    public bool IsStuck(DateTimeOffset now, TimeSpan after) =>
        Status is DocumentStatus.Pending or DocumentStatus.Processing && now - UpdatedAt >= after;

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();
}
