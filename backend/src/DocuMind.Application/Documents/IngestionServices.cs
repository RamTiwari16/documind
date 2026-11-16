using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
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
    /// <summary>
    /// The kind of failure (an exception type name, never its text) that stopped the last call early, or null. The background
    /// job logs it: this layer has no logger, and a broker that is down or switched off must not be silent.
    /// </summary>
    public string? LastFailure { get; private set; }

    public async Task<int> DispatchDueAsync(int batchSize, CancellationToken cancellationToken)
    {
        var pending = await db.OutboxMessages
            .Where(m => m.ProcessedAt == null)
            .OrderBy(m => m.OccurredAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        LastFailure = null;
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
                LastFailure = exception.GetType().Name;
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

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The document was deleted or changed between the read and the save, so nothing was saved. The message HAS gone
                // out: record only that, without touching the document, or it would go out again (and an upload published a
                // second time after the delete that followed it would leave chunks of a deleted document behind). The rest of
                // the batch is read afresh on the next round: the change tracker no longer knows these rows.
                db.ClearChangeTracker();
                await MarkProcessedAloneAsync(message.Id, cancellationToken);
                published++;
                break;
            }

            published++;
        }

        return published;
    }

    private async Task MarkProcessedAloneAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var message = await db.OutboxMessages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (message is null)
        {
            return;
        }

        message.MarkProcessed(clock.UtcNow);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Nothing else writes outbox rows once published; if even this fails the message is simply published again.
            db.ClearChangeTracker();
            LastFailure = nameof(DbUpdateConcurrencyException);
        }
    }
}

/// <summary>
/// Removes outbox rows that were published long ago. They are only a log by then, and the upload message carries the
/// original file name: keeping it for ever would keep a deleted document's name, which the audit trail deliberately never holds.
/// </summary>
public sealed class OutboxPurger(IAppDbContext db, IClock clock, IDocumentSettings settings)
{
    public const int BatchSize = 500;

    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        var cutoff = clock.UtcNow - settings.OutboxRetention;
        var old = await db.OutboxMessages
            .Where(m => m.ProcessedAt != null && m.ProcessedAt < cutoff)
            .OrderBy(m => m.ProcessedAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (old.Count == 0)
        {
            return 0;
        }

        foreach (var message in old)
        {
            db.OutboxMessages.Remove(message);
        }

        await db.SaveChangesAsync(cancellationToken);
        return old.Count;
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

public sealed class DocumentCatalog(IAppDbContext db) : IDocumentCatalog
{
    public async Task<IReadOnlyDictionary<Guid, Guid>> GetFolderIdsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return new Dictionary<Guid, Guid>();
        }

        return await db.Documents
            .Where(d => documentIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.FolderId, cancellationToken);
    }

    public async Task<IReadOnlyCollection<Guid>> GetNotReadyIdsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return [];
        }

        return await db.Documents
            .Where(d => documentIds.Contains(d.Id) && d.Status != DocumentStatus.Ready)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
    }
}

public sealed class DocumentFolderLookup(IAppDbContext db) : IDocumentFolderLookup
{
    public async Task<Guid?> FolderOfAsync(Guid documentId, CancellationToken cancellationToken) =>
        await db.Documents.Where(d => d.Id == documentId).Select(d => (Guid?)d.FolderId).FirstOrDefaultAsync(cancellationToken);
}
