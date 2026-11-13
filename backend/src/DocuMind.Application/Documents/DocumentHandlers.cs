using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;
using DocuMind.Domain.Outbox;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Documents;

/// <summary>
/// The decisions every handler of this module makes about a folder, in one place so they cannot drift apart: a caller who
/// cannot read the folder gets the same "not found" as for a folder or document that does not exist (ADR-003), and a reader
/// who cannot write gets "forbidden". A handler never trusts that its endpoint already checked.
/// </summary>
internal static class DocumentAccess
{
    public static async Task<(FolderAccess Access, Error? Denied)> CheckAsync(
        IFolderAccessService folders, Guid userId, Role role, Guid folderId, bool needsWrite, CancellationToken cancellationToken)
    {
        var result = await folders.GetAccessAsync(userId, role, folderId, cancellationToken);
        if (!result.Exists || !result.Access.CanRead)
        {
            return (FolderAccess.None, FolderAccessErrors.NotFound);
        }

        return needsWrite && !result.Access.CanWrite
            ? (result.Access, FolderAccessErrors.WriteForbidden)
            : (result.Access, null);
    }
}

public sealed class UploadDocumentCommandHandler(
    ICurrentUser currentUser,
    IFolderAccessService folders,
    IAppDbContext db,
    IFileStorage storage,
    IDocumentSettings settings,
    IAuditTrail audit,
    IClock clock,
    ICorrelationContext correlation) : ICommandHandler<UploadDocumentCommand, DocumentSummary>
{
    public async Task<Result<DocumentSummary>> Handle(UploadDocumentCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<DocumentSummary>(CommonErrors.NotSignedIn);
        }

        var (access, denied) = await DocumentAccess.CheckAsync(folders, userId, role, command.FolderId, needsWrite: true, cancellationToken);
        if (denied is not null)
        {
            return Result.Failure<DocumentSummary>(denied);
        }

        // The name is checked before a single byte is read: a ".txt" never costs more than this.
        var name = DocumentFileName.Normalize(command.FileName);
        if (name.IsFailure)
        {
            return Result.Failure<DocumentSummary>(name.Error);
        }

        var header = new byte[PdfSignature.HeaderLength];
        var read = await ReadFullyAsync(command.Content, header, cancellationToken);
        if (read < header.Length || !PdfSignature.IsPdf(header))
        {
            return Result.Failure<DocumentSummary>(DocumentErrors.NotPdf);
        }

        var stored = await storage.SaveAsync(command.FolderId, header, command.Content, settings.MaxUploadBytes, cancellationToken);
        if (stored.IsFailure)
        {
            return Result.Failure<DocumentSummary>(stored.Error);
        }

        var file = stored.Value;
        var created = Document.Create(command.FolderId, name.Value, file.StoragePath, file.SizeBytes, file.Sha256, userId, clock.UtcNow);
        if (created.IsFailure)
        {
            await storage.DeleteAsync(file.StoragePath, CancellationToken.None);
            return Result.Failure<DocumentSummary>(created.Error);
        }

        var document = created.Value;
        db.Documents.Add(document);
        db.OutboxMessages.Add(OutboxMessage.Create(
            IngestionRouting.Uploaded,
            IngestionJson.Serialize(DocumentUploadedMessage.For(document, correlation.CorrelationId)),
            clock.UtcNow));
        // Ids and sizes only: a file name can carry personal data ("Aadhaar 1234....pdf").
        audit.Record(new AuditEntry(
            AuditActions.DocumentUploaded, AuditOutcome.Success, userId, "Document", document.Id.ToString(),
            $"folder={document.FolderId};size={document.SizeBytes}"));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await storage.DeleteAsync(file.StoragePath, CancellationToken.None); // the row never existed: no orphan file
            throw;
        }

        return DocumentSummary.For(document, access.CanWrite, role);
    }

    private static async Task<int> ReadFullyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}

public sealed class ListFolderDocumentsQueryHandler(ICurrentUser currentUser, IFolderAccessService folders, IAppDbContext db)
    : IQueryHandler<ListFolderDocumentsQuery, PagedResult<DocumentSummary>>
{
    public async Task<Result<PagedResult<DocumentSummary>>> Handle(ListFolderDocumentsQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<PagedResult<DocumentSummary>>(CommonErrors.NotSignedIn);
        }

        var (access, denied) = await DocumentAccess.CheckAsync(folders, userId, role, query.FolderId, needsWrite: false, cancellationToken);
        if (denied is not null)
        {
            return Result.Failure<PagedResult<DocumentSummary>>(denied);
        }

        var inFolder = db.Documents.Where(d => d.FolderId == query.FolderId);
        var total = await inFolder.CountAsync(cancellationToken);
        var page = await inFolder
            .OrderByDescending(d => d.CreatedAt)
            .ThenByDescending(d => d.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<DocumentSummary>(
            page.Select(d => DocumentSummary.For(d, access.CanWrite, role)).ToList(), query.Page, query.PageSize, total);
    }
}

public sealed class GetDocumentQueryHandler(ICurrentUser currentUser, IFolderAccessService folders, IAppDbContext db)
    : IQueryHandler<GetDocumentQuery, DocumentSummary>
{
    public async Task<Result<DocumentSummary>> Handle(GetDocumentQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<DocumentSummary>(CommonErrors.NotSignedIn);
        }

        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == query.DocumentId, cancellationToken);
        if (document is null)
        {
            return Result.Failure<DocumentSummary>(DocumentErrors.NotFound);
        }

        var (access, denied) = await DocumentAccess.CheckAsync(folders, userId, role, document.FolderId, needsWrite: false, cancellationToken);
        return denied is not null
            ? Result.Failure<DocumentSummary>(DocumentErrors.NotFound) // not the folder error: nothing may tell "hidden" from "missing"
            : DocumentSummary.For(document, access.CanWrite, role);
    }
}

public sealed class DeleteDocumentCommandHandler(
    ICurrentUser currentUser,
    IFolderAccessService folders,
    IAppDbContext db,
    IFileStorage storage,
    IAuditTrail audit,
    IClock clock,
    ICorrelationContext correlation) : ICommandHandler<DeleteDocumentCommand>
{
    public async Task<Result> Handle(DeleteDocumentCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure(CommonErrors.NotSignedIn);
        }

        // The dispatcher marks a document Processing the moment its upload message is published, which changes the row's
        // version. A delete that races it must not fail with a spurious 409 (the user did nothing wrong, and the document
        // would stay): start again from what is in the database now, as logout does.
        for (var attempt = 1; ; attempt++)
        {
            var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == command.DocumentId, cancellationToken);
            if (document is null)
            {
                return Result.Failure(DocumentErrors.NotFound);
            }

            var (_, denied) = await DocumentAccess.CheckAsync(folders, userId, role, document.FolderId, needsWrite: true, cancellationToken);
            if (denied is not null)
            {
                return Result.Failure(denied == FolderAccessErrors.NotFound ? DocumentErrors.NotFound : denied);
            }

            db.Documents.Remove(document);
            db.OutboxMessages.Add(OutboxMessage.Create(
                IngestionRouting.Deleted,
                IngestionJson.Serialize(new DocumentDeletedMessage(document.Id, correlation.CorrelationId)),
                clock.UtcNow));
            audit.Record(new AuditEntry(
                AuditActions.DocumentDeleted, AuditOutcome.Success, userId, "Document", document.Id.ToString(), $"folder={document.FolderId}"));

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException) when (attempt < DocumentConcurrency.MaxAttempts)
            {
                db.ClearChangeTracker();
                continue;
            }

            // After the commit: if this fails the row and the chunks are already gone and only an unreachable file remains.
            await storage.DeleteAsync(document.StoragePath, CancellationToken.None);
            return Result.Success();
        }
    }
}

public sealed class ReprocessDocumentCommandHandler(
    ICurrentUser currentUser,
    IFolderAccessService folders,
    IAppDbContext db,
    IAuditTrail audit,
    IClock clock,
    ICorrelationContext correlation) : ICommandHandler<ReprocessDocumentCommand>
{
    public async Task<Result> Handle(ReprocessDocumentCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure(CommonErrors.NotSignedIn);
        }

        // Same race as Delete: the dispatcher may change the row between the read and the save. Start again from the
        // database: if the document is now Processing the retry answers with the proper state conflict.
        for (var attempt = 1; ; attempt++)
        {
            var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == command.DocumentId, cancellationToken);
            if (document is null)
            {
                return Result.Failure(DocumentErrors.NotFound);
            }

            var (_, denied) = await DocumentAccess.CheckAsync(folders, userId, role, document.FolderId, needsWrite: true, cancellationToken);
            if (denied is not null)
            {
                return Result.Failure(denied == FolderAccessErrors.NotFound ? DocumentErrors.NotFound : denied);
            }

            var requested = document.RequestReprocess(clock.UtcNow);
            if (requested.IsFailure)
            {
                return requested;
            }

            db.OutboxMessages.Add(OutboxMessage.Create(
                IngestionRouting.Uploaded,
                IngestionJson.Serialize(DocumentUploadedMessage.For(document, correlation.CorrelationId)),
                clock.UtcNow));
            audit.Record(new AuditEntry(
                AuditActions.DocumentReprocessRequested, AuditOutcome.Success, userId, "Document", document.Id.ToString(), $"folder={document.FolderId}"));

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return Result.Success();
            }
            catch (DbUpdateConcurrencyException) when (attempt < DocumentConcurrency.MaxAttempts)
            {
                db.ClearChangeTracker();
            }
        }
    }
}

internal static class DocumentConcurrency
{
    /// <summary>How often a command starts over after losing an optimistic-concurrency check (to the dispatcher, usually).</summary>
    public const int MaxAttempts = 3;
}
