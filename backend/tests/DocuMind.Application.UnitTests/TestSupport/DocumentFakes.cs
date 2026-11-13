using System.Security.Cryptography;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Documents;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.TestSupport;

/// <summary>Files in a dictionary. Enforces the size cap the way the real storage does (while copying).</summary>
internal sealed class FakeFileStorage : IFileStorage
{
    public Dictionary<string, byte[]> Files { get; } = [];

    public List<string> Deleted { get; } = [];

    /// <summary>How many times the unit of work had been saved when each delete happened (a delete must follow the commit).</summary>
    public List<int> SavesSeenAtDelete { get; } = [];

    public Func<int>? SaveCalls { get; set; }

    public Exception? SaveException { get; set; }

    public async Task<Result<StoredFile>> SaveAsync(
        Guid folderId, ReadOnlyMemory<byte> header, Stream rest, long maxBytes, CancellationToken cancellationToken)
    {
        if (SaveException is not null)
        {
            throw SaveException;
        }

        using var buffer = new MemoryStream();
        buffer.Write(header.Span);
        var chunk = new byte[8192];
        int read;
        while ((read = await rest.ReadAsync(chunk, cancellationToken)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > maxBytes)
            {
                return Result.Failure<StoredFile>(DocumentErrors.TooLarge(maxBytes));
            }
        }

        var bytes = buffer.ToArray();
        var path = $"{folderId:N}/{Guid.NewGuid():N}.pdf";
        Files[path] = bytes;
        return new StoredFile(path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    public Task DeleteAsync(string storagePath, CancellationToken cancellationToken)
    {
        SavesSeenAtDelete.Add(SaveCalls?.Invoke() ?? -1);
        Files.Remove(storagePath);
        Deleted.Add(storagePath);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingPublisher : IMessagePublisher
{
    public List<(string RoutingKey, string PayloadJson, string? CorrelationId)> Published { get; } = [];

    /// <summary>Fails the call with this exception for every message whose payload contains the given text.</summary>
    public Dictionary<string, Exception> FailWhenPayloadContains { get; } = [];

    public Task PublishAsync(string routingKey, string payloadJson, string? correlationId, CancellationToken cancellationToken)
    {
        foreach (var (text, error) in FailWhenPayloadContains)
        {
            if (payloadJson.Contains(text, StringComparison.Ordinal))
            {
                throw error;
            }
        }

        Published.Add((routingKey, payloadJson, correlationId));
        return Task.CompletedTask;
    }
}

internal sealed class FixedDocumentSettings(long maxUploadBytes = 20 * 1024 * 1024, int stuckMinutes = 30, int outboxRetentionDays = 7)
    : IDocumentSettings
{
    public long MaxUploadBytes { get; } = maxUploadBytes;

    public TimeSpan StuckAfter { get; } = TimeSpan.FromMinutes(stuckMinutes);

    public TimeSpan OutboxRetention { get; } = TimeSpan.FromDays(outboxRetentionDays);
}

internal static class Pdf
{
    /// <summary>A stream that starts like a PDF and is padded to the wanted length.</summary>
    public static MemoryStream Stream(int length = 2048)
    {
        var bytes = new byte[length];
        Encoding.ASCII.GetBytes("%PDF-1.7\n").CopyTo(bytes, 0);
        return new MemoryStream(bytes);
    }

    public static MemoryStream Of(string text) => new(Encoding.Latin1.GetBytes(text));
}

/// <summary>
/// The common set-up of the Documents tests: a database of lists, one folder, folder access answers, a storage in memory and
/// the recorders. Access defaults to "folder does not exist"; tests open up what they need.
/// </summary>
internal sealed class DocumentWorld
{
    public DocumentWorld()
    {
        Storage.SaveCalls = () => Db.SaveCalls;
        Access.GetAccessAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new FolderAccessResult(false, FolderAccess.None));
        SetAccess(FolderId, canRead: true, canWrite: true);
    }

    public FakeDb Db { get; } = new();

    public FakeClock Clock { get; } = FakeClock.At2026();

    public RecordingAuditTrail Audit { get; } = new();

    public FakeFileStorage Storage { get; } = new();

    public IFolderAccessService Access { get; } = Substitute.For<IFolderAccessService>();

    public FixedDocumentSettings Settings { get; set; } = new();

    public FixedCorrelation Correlation { get; } = new("corr-1");

    public Guid FolderId { get; } = Guid.NewGuid();

    public void SetAccess(Guid folderId, bool canRead, bool canWrite, bool exists = true) =>
        Access.GetAccessAsync(Arg.Any<Guid>(), Arg.Any<Role>(), folderId, Arg.Any<CancellationToken>())
            .Returns(new FolderAccessResult(exists, new FolderAccess(canRead, canWrite)));

    public Document AddDocument(DocumentStatus status = DocumentStatus.Ready, Guid? folderId = null, string name = "Leave policy.pdf")
    {
        var document = Document.Create(
            folderId ?? FolderId, name, $"{FolderId:N}/{Guid.NewGuid():N}.pdf", 4096, new string('b', 64), Guid.NewGuid(), Clock.UtcNow).Value;
        switch (status)
        {
            case DocumentStatus.Processing:
                document.MarkProcessing(Clock.UtcNow);
                break;
            case DocumentStatus.Ready:
                document.MarkReady(6, false, Clock.UtcNow);
                break;
            case DocumentStatus.Failed:
                document.MarkFailed("Pdf.Encrypted", Clock.UtcNow);
                break;
        }

        Db.Documents.Add(document);
        Storage.Files[document.StoragePath] = [1, 2, 3];
        return document;
    }
}
