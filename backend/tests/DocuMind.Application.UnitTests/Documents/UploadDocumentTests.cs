using System.Text.Json;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A1, A2, A3: who may upload, what is accepted, and that the row, the outbox message and the audit entry commit together.</summary>
public class UploadDocumentTests
{
    private readonly DocumentWorld _w = new();

    private Task<Result<DocumentSummary>> Upload(TestCurrentUser user, string name = "Leave policy.pdf", Stream? content = null, Guid? folder = null) =>
        new UploadDocumentCommandHandler(user, _w.Access, _w.Db.Context, _w.Storage, _w.Settings, _w.Audit, _w.Clock, _w.Correlation)
            .Handle(new UploadDocumentCommand(folder ?? _w.FolderId, name, content ?? Pdf.Stream()), CancellationToken.None);

    // --- the happy path --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_manager_with_write_access_uploads_a_pdf_and_gets_a_pending_document()
    {
        var manager = TestCurrentUser.As(Role.Manager);

        var result = await Upload(manager);

        result.IsSuccess.ShouldBeTrue();
        var summary = result.Value;
        summary.FileName.ShouldBe("Leave policy.pdf");
        summary.Status.ShouldBe(DocumentStatus.Pending);
        summary.FolderId.ShouldBe(_w.FolderId);
        summary.SizeBytes.ShouldBe(2048);
        summary.ChunkCount.ShouldBe(0);
        summary.InjectionFlagged.ShouldBeNull();
        _w.Db.Documents.ShouldHaveSingleItem().Id.ShouldBe(summary.Id);
    }

    [Fact]
    public async Task An_admin_can_upload_to_any_existing_folder()
    {
        _w.SetAccess(_w.FolderId, canRead: true, canWrite: true);

        (await Upload(TestCurrentUser.As(Role.Admin))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task The_file_is_stored_under_a_random_name_and_the_row_points_at_it()
    {
        var result = await Upload(TestCurrentUser.As(Role.Manager), name: @"C:\Users\ram\secret plans.pdf");

        var document = _w.Db.Documents.ShouldHaveSingleItem();
        var path = _w.Storage.Files.ShouldHaveSingleItem().Key;
        document.StoragePath.ShouldBe(path);
        path.ShouldStartWith(_w.FolderId.ToString("N") + "/");
        path.ShouldEndWith(".pdf");
        path.ShouldNotContain("secret");
        result.Value.FileName.ShouldBe("secret plans.pdf");
    }

    [Fact]
    public async Task The_row_keeps_the_sha256_and_size_of_the_stored_bytes()
    {
        await Upload(TestCurrentUser.As(Role.Manager), content: Pdf.Of("%PDF-1.4 hello"));

        var document = _w.Db.Documents.ShouldHaveSingleItem();
        document.SizeBytes.ShouldBe("%PDF-1.4 hello".Length);
        document.ContentHash.ShouldBe(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("%PDF-1.4 hello"u8)).ToLowerInvariant());
    }

    // --- the outbox message and the audit entry --------------------------------------------------------------------

    [Fact]
    public async Task One_save_commits_the_document_the_outbox_message_and_the_audit_entry_together()
    {
        var manager = TestCurrentUser.As(Role.Manager);

        var result = await Upload(manager);

        _w.Db.SaveCalls.ShouldBe(1);
        var message = _w.Db.OutboxMessages.ShouldHaveSingleItem();
        message.Type.ShouldBe("document.uploaded");
        var payload = JsonDocument.Parse(message.PayloadJson).RootElement;
        var document = _w.Db.Documents.Single();
        payload.GetProperty("documentId").GetGuid().ShouldBe(result.Value.Id);
        payload.GetProperty("folderId").GetGuid().ShouldBe(_w.FolderId);
        payload.GetProperty("storagePath").GetString().ShouldBe(document.StoragePath);
        payload.GetProperty("contentHash").GetString().ShouldBe(document.ContentHash);
        payload.GetProperty("fileName").GetString().ShouldBe("Leave policy.pdf");
        payload.GetProperty("correlationId").GetString().ShouldBe("corr-1");

        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.DocumentUploaded);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(manager.UserId);
        entry.ResourceType.ShouldBe("Document");
        entry.ResourceId.ShouldBe(result.Value.Id.ToString());
    }

    [Fact]
    public async Task The_audit_details_hold_ids_and_sizes_but_never_the_file_name()
    {
        await Upload(TestCurrentUser.As(Role.Manager), name: "Aadhaar 1234 5678 9012 - Ram Kumar.pdf");

        var details = _w.Audit.Entries.Single().Details!;
        details.ShouldContain(_w.FolderId.ToString());
        details.ShouldContain("size=2048");
        details.ShouldNotContain("Aadhaar");
        details.ShouldNotContain("Ram");
    }

    // --- who may upload --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_manager_with_read_only_access_cannot_upload_and_nothing_is_stored()
    {
        _w.SetAccess(_w.FolderId, canRead: true, canWrite: false);

        var result = await Upload(TestCurrentUser.As(Role.Manager));

        result.Error.ShouldBe(FolderAccessErrors.WriteForbidden);
        NothingWasChanged();
    }

    [Fact]
    public async Task A_folder_the_caller_cannot_read_looks_exactly_like_one_that_does_not_exist()
    {
        _w.SetAccess(_w.FolderId, canRead: false, canWrite: false);
        var unreadable = await Upload(TestCurrentUser.As(Role.Manager));
        var unknown = await Upload(TestCurrentUser.As(Role.Manager), folder: Guid.NewGuid());

        unreadable.Error.ShouldBe(FolderAccessErrors.NotFound);
        unknown.Error.ShouldBe(unreadable.Error);
        NothingWasChanged();
    }

    // --- what is accepted ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_file_that_is_not_a_pdf_is_refused_even_with_a_pdf_name()
    {
        var result = await Upload(TestCurrentUser.As(Role.Manager), content: Pdf.Of("MZ this is an executable"));

        result.Error.ShouldBe(DocumentErrors.NotPdf);
        NothingWasChanged();
    }

    [Theory]
    [InlineData("")]
    [InlineData("%PD")]
    [InlineData("%PDF")]
    public async Task A_file_shorter_than_the_pdf_marker_is_not_a_pdf(string content)
    {
        var result = await Upload(TestCurrentUser.As(Role.Manager), content: Pdf.Of(content));

        result.Error.ShouldBe(DocumentErrors.NotPdf);
        NothingWasChanged();
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("policy.pdf.exe")]
    [InlineData("policy")]
    public async Task A_pdf_with_another_extension_is_refused_without_reading_it(string name)
    {
        var content = Pdf.Stream();

        var result = await Upload(TestCurrentUser.As(Role.Manager), name, content);

        result.Error.ShouldBe(DocumentErrors.NotPdf);
        content.Position.ShouldBe(0); // the stream was never touched
        NothingWasChanged();
    }

    [Fact]
    public async Task A_file_over_the_size_cap_is_refused_and_nothing_remains()
    {
        _w.Settings = new FixedDocumentSettings(maxUploadBytes: 1000);

        var result = await Upload(TestCurrentUser.As(Role.Manager), content: Pdf.Stream(5000));

        result.Error.Type.ShouldBe(ErrorType.PayloadTooLarge);
        result.Error.Code.ShouldBe("Document.TooLarge");
        NothingWasChanged();
    }

    [Fact]
    public async Task A_file_exactly_at_the_size_cap_is_accepted()
    {
        _w.Settings = new FixedDocumentSettings(maxUploadBytes: 2048);

        (await Upload(TestCurrentUser.As(Role.Manager), content: Pdf.Stream(2048))).IsSuccess.ShouldBeTrue();
    }

    // --- failure after the file was stored -------------------------------------------------------------------------

    [Fact]
    public async Task If_the_commit_fails_the_stored_file_is_removed_and_the_failure_surfaces()
    {
        _w.Db.SaveException = new InvalidOperationException("database is down");

        await Should.ThrowAsync<InvalidOperationException>(() => Upload(TestCurrentUser.As(Role.Manager)));

        _w.Storage.Files.ShouldBeEmpty();
        _w.Storage.Deleted.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task If_storing_the_file_fails_nothing_is_added_to_the_unit_of_work()
    {
        _w.Storage.SaveException = new IOException("disk full");

        await Should.ThrowAsync<IOException>(() => Upload(TestCurrentUser.As(Role.Manager)));

        _w.Db.Documents.ShouldBeEmpty();
        _w.Db.OutboxMessages.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(0);
    }

    private void NothingWasChanged()
    {
        _w.Storage.Files.ShouldBeEmpty();
        _w.Db.Documents.ShouldBeEmpty();
        _w.Db.OutboxMessages.ShouldBeEmpty();
        _w.Audit.Entries.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(0);
    }
}
