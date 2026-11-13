using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A2, A7: who sees which documents, and what each caller may learn about them.</summary>
public class DocumentQueryTests
{
    private readonly DocumentWorld _w = new();

    private Task<Result<PagedResult<DocumentSummary>>> List(TestCurrentUser user, Guid? folder = null, int page = 1, int pageSize = 50) =>
        new ListFolderDocumentsQueryHandler(user, _w.Access, _w.Db.Context)
            .Handle(new ListFolderDocumentsQuery(folder ?? _w.FolderId, page, pageSize), CancellationToken.None);

    private Task<Result<DocumentSummary>> Get(TestCurrentUser user, Guid documentId) =>
        new GetDocumentQueryHandler(user, _w.Access, _w.Db.Context).Handle(new GetDocumentQuery(documentId), CancellationToken.None);

    // --- listing a folder ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_documents_of_the_folder_come_back_newest_first_and_only_those_of_that_folder()
    {
        var older = _w.AddDocument(name: "older.pdf");
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddHours(1);
        var newer = _w.AddDocument(name: "newer.pdf");
        var elsewhere = Guid.NewGuid();
        _w.SetAccess(elsewhere, canRead: true, canWrite: false);
        _w.AddDocument(folderId: elsewhere, name: "other-folder.pdf");

        var result = await List(TestCurrentUser.As(Role.Viewer));

        result.Value.Items.Select(d => d.Id).ShouldBe([newer.Id, older.Id]);
        result.Value.TotalCount.ShouldBe(2);
    }

    [Fact]
    public async Task Listing_is_paged_with_a_total()
    {
        for (var i = 0; i < 5; i++)
        {
            _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(1);
            _w.AddDocument(name: $"doc{i}.pdf");
        }

        var second = await List(TestCurrentUser.As(Role.Viewer), page: 2, pageSize: 2);

        second.Value.Items.Select(d => d.FileName).ShouldBe(["doc2.pdf", "doc1.pdf"]);
        second.Value.Page.ShouldBe(2);
        second.Value.PageSize.ShouldBe(2);
        second.Value.TotalCount.ShouldBe(5);
    }

    [Fact]
    public async Task A_folder_the_caller_cannot_read_is_not_found_for_listing_too()
    {
        _w.SetAccess(_w.FolderId, canRead: false, canWrite: false);
        _w.AddDocument();

        var result = await List(TestCurrentUser.As(Role.Viewer));

        result.Error.ShouldBe(FolderAccessErrors.NotFound);
    }

    [Fact]
    public async Task An_unknown_folder_is_not_found()
    {
        (await List(TestCurrentUser.As(Role.Admin), folder: Guid.NewGuid())).Error.ShouldBe(FolderAccessErrors.NotFound);
    }

    // --- what each caller sees -------------------------------------------------------------------------------------

    private async Task<DocumentSummary> FailedAndFlagged(TestCurrentUser user, bool canWrite)
    {
        _w.SetAccess(_w.FolderId, canRead: true, canWrite: canWrite);
        var document = _w.AddDocument(DocumentStatus.Failed);
        document.MarkReady(4, injectionFlagged: true, _w.Clock.UtcNow);
        document.RequestReprocess(_w.Clock.UtcNow);
        document.MarkFailed("Pdf.Encrypted", _w.Clock.UtcNow);

        return (await List(user)).Value.Items.Single();
    }

    [Fact]
    public async Task A_viewer_sees_neither_the_error_code_nor_the_injection_flag()
    {
        var summary = await FailedAndFlagged(TestCurrentUser.As(Role.Viewer), canWrite: false);

        summary.Status.ShouldBe(DocumentStatus.Failed);
        summary.ErrorCode.ShouldBeNull();
        summary.InjectionFlagged.ShouldBeNull();
    }

    [Fact]
    public async Task A_manager_who_can_write_sees_the_error_code_but_not_the_injection_flag()
    {
        var summary = await FailedAndFlagged(TestCurrentUser.As(Role.Manager), canWrite: true);

        summary.ErrorCode.ShouldBe("Pdf.Encrypted");
        summary.InjectionFlagged.ShouldBeNull();
    }

    [Fact]
    public async Task A_manager_with_read_only_access_does_not_see_the_error_code()
    {
        (await FailedAndFlagged(TestCurrentUser.As(Role.Manager), canWrite: false)).ErrorCode.ShouldBeNull();
    }

    [Fact]
    public async Task Only_the_admin_sees_the_injection_flag()
    {
        var summary = await FailedAndFlagged(TestCurrentUser.As(Role.Admin), canWrite: true);

        summary.InjectionFlagged.ShouldBe(true);
        summary.ErrorCode.ShouldBe("Pdf.Encrypted");
    }

    [Fact]
    public async Task The_admin_sees_false_for_a_clean_document_not_a_missing_value()
    {
        _w.AddDocument(DocumentStatus.Ready);

        var summary = (await List(TestCurrentUser.As(Role.Admin))).Value.Items.Single();

        summary.InjectionFlagged.ShouldBe(false);
    }

    // --- one document ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_reader_gets_one_document()
    {
        var document = _w.AddDocument();

        var result = await Get(TestCurrentUser.As(Role.Viewer), document.Id);

        result.Value.Id.ShouldBe(document.Id);
        result.Value.FileName.ShouldBe("Leave policy.pdf");
        result.Value.ChunkCount.ShouldBe(6);
    }

    [Fact]
    public async Task A_document_in_an_unreadable_folder_is_not_found_exactly_like_a_missing_one()
    {
        var hidden = Guid.NewGuid();
        _w.SetAccess(hidden, canRead: false, canWrite: false);
        var document = _w.AddDocument(folderId: hidden);

        var unreadable = await Get(TestCurrentUser.As(Role.Viewer), document.Id);
        var missing = await Get(TestCurrentUser.As(Role.Viewer), Guid.NewGuid());

        unreadable.Error.ShouldBe(DocumentErrors.NotFound);
        missing.Error.ShouldBe(unreadable.Error);
    }

    [Fact]
    public async Task The_admin_flag_rule_holds_for_a_single_document_too()
    {
        var document = _w.AddDocument();
        document.MarkReady(3, injectionFlagged: true, _w.Clock.UtcNow);

        (await Get(TestCurrentUser.As(Role.Admin), document.Id)).Value.InjectionFlagged.ShouldBe(true);
        (await Get(TestCurrentUser.As(Role.Manager), document.Id)).Value.InjectionFlagged.ShouldBeNull();
        (await Get(TestCurrentUser.As(Role.Viewer), document.Id)).Value.InjectionFlagged.ShouldBeNull();
    }
}
