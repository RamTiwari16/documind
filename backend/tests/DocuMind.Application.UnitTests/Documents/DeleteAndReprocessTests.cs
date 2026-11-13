using System.Text.Json;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A2, A3, A6, A14: deleting and reprocessing need write access and commit their state with an outbox message.</summary>
public class DeleteAndReprocessTests
{
    private readonly DocumentWorld _w = new();

    private Task<Result> Delete(TestCurrentUser user, Guid documentId) =>
        new DeleteDocumentCommandHandler(user, _w.Access, _w.Db.Context, _w.Storage, _w.Audit, _w.Clock, _w.Correlation)
            .Handle(new DeleteDocumentCommand(documentId), CancellationToken.None);

    private Task<Result> Reprocess(TestCurrentUser user, Guid documentId) =>
        new ReprocessDocumentCommandHandler(user, _w.Access, _w.Db.Context, _w.Audit, _w.Clock, _w.Correlation)
            .Handle(new ReprocessDocumentCommand(documentId), CancellationToken.None);

    // --- delete ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_writer_deletes_the_row_and_announces_it_in_the_same_commit()
    {
        var manager = TestCurrentUser.As(Role.Manager);
        var document = _w.AddDocument();

        var result = await Delete(manager, document.Id);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.Documents.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(1);
        var message = _w.Db.OutboxMessages.ShouldHaveSingleItem();
        message.Type.ShouldBe("document.deleted");
        var payload = JsonDocument.Parse(message.PayloadJson).RootElement;
        payload.GetProperty("documentId").GetGuid().ShouldBe(document.Id);
        payload.GetProperty("correlationId").GetString().ShouldBe("corr-1");
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.DocumentDeleted);
        entry.UserId.ShouldBe(manager.UserId);
        entry.ResourceId.ShouldBe(document.Id.ToString());
        entry.Details!.ShouldNotContain("Leave policy");
    }

    [Fact]
    public async Task The_file_is_removed_only_after_the_commit_succeeded()
    {
        var document = _w.AddDocument();

        await Delete(TestCurrentUser.As(Role.Admin), document.Id);

        _w.Storage.Deleted.ShouldBe([document.StoragePath]);
        _w.Storage.SavesSeenAtDelete.ShouldBe([1]);
    }

    [Fact]
    public async Task If_the_commit_fails_the_file_stays_and_the_failure_surfaces()
    {
        var document = _w.AddDocument();
        _w.Db.SaveException = new InvalidOperationException("database is down");

        await Should.ThrowAsync<InvalidOperationException>(() => Delete(TestCurrentUser.As(Role.Admin), document.Id));

        _w.Storage.Deleted.ShouldBeEmpty();
        _w.Storage.Files.ShouldContainKey(document.StoragePath);
    }

    [Fact]
    public async Task A_reader_without_write_access_cannot_delete()
    {
        _w.SetAccess(_w.FolderId, canRead: true, canWrite: false);
        var document = _w.AddDocument();

        var result = await Delete(TestCurrentUser.As(Role.Manager), document.Id);

        result.Error.ShouldBe(FolderAccessErrors.WriteForbidden);
        _w.Db.Documents.ShouldHaveSingleItem();
        _w.Db.OutboxMessages.ShouldBeEmpty();
        _w.Storage.Deleted.ShouldBeEmpty();
    }

    [Fact]
    public async Task Deleting_a_document_in_an_unreadable_folder_or_a_missing_document_is_one_and_the_same_not_found()
    {
        var hidden = Guid.NewGuid();
        _w.SetAccess(hidden, canRead: false, canWrite: false);
        var document = _w.AddDocument(folderId: hidden);

        var unreadable = await Delete(TestCurrentUser.As(Role.Manager), document.Id);
        var missing = await Delete(TestCurrentUser.As(Role.Manager), Guid.NewGuid());

        unreadable.Error.ShouldBe(DocumentErrors.NotFound);
        missing.Error.ShouldBe(unreadable.Error);
        _w.Db.Documents.ShouldHaveSingleItem();
    }

    // --- reprocess -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(DocumentStatus.Failed)]
    [InlineData(DocumentStatus.Ready)]
    public async Task A_finished_document_goes_back_to_pending_with_a_new_upload_message(DocumentStatus status)
    {
        var manager = TestCurrentUser.As(Role.Manager);
        var document = _w.AddDocument(status);

        var result = await Reprocess(manager, document.Id);

        result.IsSuccess.ShouldBeTrue();
        document.Status.ShouldBe(DocumentStatus.Pending);
        document.ErrorCode.ShouldBeNull();
        _w.Db.SaveCalls.ShouldBe(1);
        var message = _w.Db.OutboxMessages.ShouldHaveSingleItem();
        message.Type.ShouldBe("document.uploaded");
        var payload = JsonDocument.Parse(message.PayloadJson).RootElement;
        payload.GetProperty("documentId").GetGuid().ShouldBe(document.Id);
        payload.GetProperty("storagePath").GetString().ShouldBe(document.StoragePath);
        payload.GetProperty("contentHash").GetString().ShouldBe(document.ContentHash);
        payload.GetProperty("fileName").GetString().ShouldBe(document.FileName);
        payload.GetProperty("correlationId").GetString().ShouldBe("corr-1");
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.DocumentReprocessRequested);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(manager.UserId);
    }

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    public async Task A_document_still_being_worked_on_cannot_be_reprocessed_and_nothing_is_queued(DocumentStatus status)
    {
        var document = _w.AddDocument(status);

        var result = await Reprocess(TestCurrentUser.As(Role.Manager), document.Id);

        result.Error.Type.ShouldBe(ErrorType.Conflict);
        _w.Db.OutboxMessages.ShouldBeEmpty();
        _w.Audit.Entries.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(0);
        document.Status.ShouldBe(status);
    }

    [Fact]
    public async Task A_reader_without_write_access_cannot_reprocess()
    {
        _w.SetAccess(_w.FolderId, canRead: true, canWrite: false);
        var document = _w.AddDocument(DocumentStatus.Failed);

        var result = await Reprocess(TestCurrentUser.As(Role.Manager), document.Id);

        result.Error.ShouldBe(FolderAccessErrors.WriteForbidden);
        document.Status.ShouldBe(DocumentStatus.Failed);
        _w.Db.OutboxMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Reprocessing_an_unreadable_or_missing_document_is_not_found()
    {
        var hidden = Guid.NewGuid();
        _w.SetAccess(hidden, canRead: false, canWrite: false);
        var document = _w.AddDocument(DocumentStatus.Failed, folderId: hidden);

        (await Reprocess(TestCurrentUser.As(Role.Manager), document.Id)).Error.ShouldBe(DocumentErrors.NotFound);
        (await Reprocess(TestCurrentUser.As(Role.Manager), Guid.NewGuid())).Error.ShouldBe(DocumentErrors.NotFound);
        document.Status.ShouldBe(DocumentStatus.Failed);
    }

    // --- the race with the dispatcher (independent review of M2) --------------------------------------------------------

    [Fact]
    public async Task A_delete_that_loses_a_race_with_the_dispatcher_starts_again_and_succeeds()
    {
        // The dispatcher marks a document Processing when its upload message goes out, which changes the row version:
        // the first save of the delete is refused. The user did nothing wrong, so the delete runs again.
        var document = _w.AddDocument(DocumentStatus.Pending);
        _w.Db.SaveFailuresOnce.Enqueue(new DbUpdateConcurrencyException());
        _w.Db.OnClearTracker = () =>
        {
            _w.Db.Documents.Clear();
            _w.Db.Documents.Add(document);
            _w.Db.OutboxMessages.Clear();
            _w.Audit.Entries.Clear();
        };

        var result = await Delete(TestCurrentUser.As(Role.Manager), document.Id);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.SaveCalls.ShouldBe(2);
        _w.Db.ClearTrackerCalls.ShouldBe(1);
        _w.Db.Documents.ShouldBeEmpty();
        _w.Db.OutboxMessages.ShouldHaveSingleItem().Type.ShouldBe("document.deleted");
        _w.Audit.Entries.ShouldHaveSingleItem();
        _w.Storage.Deleted.ShouldBe([document.StoragePath]);
    }

    [Fact]
    public async Task A_delete_that_keeps_losing_gives_up_with_the_conflict_and_leaves_the_file_alone()
    {
        var document = _w.AddDocument();
        _w.Db.SaveException = new DbUpdateConcurrencyException();
        _w.Db.OnClearTracker = () =>
        {
            _w.Db.Documents.Clear();
            _w.Db.Documents.Add(document); // the database still holds the document: nothing was committed
        };

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Delete(TestCurrentUser.As(Role.Manager), document.Id));

        _w.Db.SaveCalls.ShouldBe(3);
        _w.Storage.Deleted.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_delete_that_finds_the_document_gone_when_it_starts_again_is_not_found()
    {
        var document = _w.AddDocument();
        _w.Db.SaveFailuresOnce.Enqueue(new DbUpdateConcurrencyException());
        _w.Db.OnClearTracker = () => _w.Db.Documents.Clear(); // somebody else deleted it first

        var result = await Delete(TestCurrentUser.As(Role.Manager), document.Id);

        result.Error.ShouldBe(DocumentErrors.NotFound);
        _w.Storage.Deleted.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_reprocess_that_loses_a_race_and_finds_the_document_busy_answers_with_the_state_conflict()
    {
        var document = _w.AddDocument(DocumentStatus.Failed);
        _w.Db.SaveFailuresOnce.Enqueue(new DbUpdateConcurrencyException());
        _w.Db.OnClearTracker = () =>
        {
            _w.Db.OutboxMessages.Clear();
            _w.Audit.Entries.Clear();
            document.MarkProcessing(_w.Clock.UtcNow); // what the database holds now: somebody else got there first
        };

        var result = await Reprocess(TestCurrentUser.As(Role.Manager), document.Id);

        result.Error.Type.ShouldBe(ErrorType.Conflict);
        _w.Db.SaveCalls.ShouldBe(1);
        _w.Db.OutboxMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_reprocess_that_loses_a_race_but_is_still_allowed_starts_again_and_succeeds()
    {
        var document = _w.AddDocument(DocumentStatus.Failed);
        _w.Db.SaveFailuresOnce.Enqueue(new DbUpdateConcurrencyException());
        _w.Db.OnClearTracker = () =>
        {
            _w.Db.OutboxMessages.Clear();
            _w.Audit.Entries.Clear();
            document.MarkFailed("Pdf.Unreadable", _w.Clock.UtcNow); // back to what the database holds: still Failed
        };

        var result = await Reprocess(TestCurrentUser.As(Role.Manager), document.Id);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.SaveCalls.ShouldBe(2);
        _w.Db.OutboxMessages.ShouldHaveSingleItem().Type.ShouldBe("document.uploaded");
        document.Status.ShouldBe(DocumentStatus.Pending);
    }
}
