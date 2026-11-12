using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Documents;

/// <summary>
/// Applies the worker's answers to documents. These are system events, not user commands: nobody is signed in, so they do not
/// go through the access guard (only the message consumer calls them) and their audit entries have no user.
/// </summary>
public sealed class IngestionResultService(IAppDbContext db, IAuditTrail audit, IClock clock) : IIngestionResultService
{
    public async Task<IngestionApplyResult> ApplyIngestedAsync(
        Guid documentId, int chunkCount, IReadOnlyCollection<string> injectionFlags, CancellationToken cancellationToken)
    {
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null)
        {
            return IngestionApplyResult.Ignored; // deleted while the worker was busy
        }

        document.MarkReady(chunkCount, injectionFlagged: injectionFlags.Count > 0, clock.UtcNow);
        audit.Record(new AuditEntry(
            AuditActions.DocumentIngested, AuditOutcome.Success, null, "Document", document.Id.ToString(),
            $"chunks={chunkCount};injectionFlags={injectionFlags.Count}"));
        await db.SaveChangesAsync(cancellationToken);
        return IngestionApplyResult.Applied;
    }

    public async Task<IngestionApplyResult> ApplyFailedAsync(Guid documentId, string errorCode, CancellationToken cancellationToken)
    {
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null || !document.MarkFailed(errorCode, clock.UtcNow))
        {
            return IngestionApplyResult.Ignored;
        }

        audit.Record(new AuditEntry(
            AuditActions.DocumentIngestionFailed, AuditOutcome.Failure, null, "Document", document.Id.ToString(), $"error={document.ErrorCode}"));
        await db.SaveChangesAsync(cancellationToken);
        return IngestionApplyResult.Applied;
    }
}

/// <summary>
/// Publishes the outbox, oldest first. At least once: a crash after publishing and before saving sends the message again,
/// which the worker tolerates (idempotent). Messages for one document must keep their order (an upload must not overtake the
/// delete that follows it), so the first message that fails, or is still backing off, stops the batch.
/// </summary>
public sealed class OutboxDispatchService(IAppDbContext db, IMessagePublisher publisher, IClock clock)
{
    public async Task<int> DispatchDueAsync(int batchSize, CancellationToken cancellationToken)
    {
        var pending = await db.OutboxMessages
            .Where(m => m.ProcessedAt == null)
            .OrderBy(m => m.OccurredAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var published = 0;
        foreach (var message in pending)
        {
            if (!message.IsDue(clock.UtcNow))
            {
                break;
            }

            try
            {
                await publisher.PublishAsync(message.Type, message.PayloadJson, IngestionJson.CorrelationIdOf(message.PayloadJson), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                message.RecordFailure($"{exception.GetType().Name}: {exception.Message}", clock.UtcNow);
                await db.SaveChangesAsync(cancellationToken);
                break;
            }

            message.MarkProcessed(clock.UtcNow);
            if (message.Type == IngestionRouting.Uploaded && IngestionJson.GuidField(message.PayloadJson, "documentId") is { } documentId)
            {
                var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken);
                document?.MarkProcessing(clock.UtcNow);
            }

            await db.SaveChangesAsync(cancellationToken);
            published++;
        }

        return published;
    }
}

/// <summary>
/// Fails the documents nobody is going to answer for: the worker was down for too long, a message was lost, or a poison message
/// that kept killing the worker ended in the dead-letter queue without a "failed" event. A person can then Reprocess.
/// </summary>
public sealed class StuckDocumentSweeper(IAppDbContext db, IAuditTrail audit, IClock clock, IDocumentSettings settings)
{
    public const string TimedOut = "Ingestion.TimedOut";

    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var inFlight = await db.Documents
            .Where(d => d.Status == DocumentStatus.Pending || d.Status == DocumentStatus.Processing)
            .ToListAsync(cancellationToken);

        var now = clock.UtcNow;
        var swept = 0;
        foreach (var document in inFlight.Where(d => d.IsStuck(now, settings.StuckAfter)))
        {
            document.MarkFailed(TimedOut, now);
            audit.Record(new AuditEntry(
                AuditActions.DocumentIngestionFailed, AuditOutcome.Failure, null, "Document", document.Id.ToString(), $"error={TimedOut}"));
            swept++;
        }

        if (swept > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return swept;
    }
}

public sealed class DocumentFolderLookup(IAppDbContext db) : IDocumentFolderLookup
{
    public async Task<Guid?> FolderOfAsync(Guid documentId, CancellationToken cancellationToken) =>
        await db.Documents.Where(d => d.Id == documentId).Select(d => (Guid?)d.FolderId).FirstOrDefaultAsync(cancellationToken);
}
