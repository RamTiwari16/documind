using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Tools;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Tools;

/// <summary>
/// The five tools one by one, behind the guard like production (M6 plan N3, N4, N7): what each asks the other modules for (the caller's own
/// id and CURRENT role), how the answer is capped and cut, and that an unreadable document answers exactly like a missing one.
/// </summary>
public class ToolHandlerTests
{
    // --- list_my_folders ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task list_my_folders_returns_the_folders_with_their_write_flag_ordered_by_name()
    {
        var w = new ToolsWorld(Role.Manager);
        w.Folders.ListReadableAsync(w.UserId, Role.Manager, Arg.Any<CancellationToken>())
            .Returns([new AccessibleFolder(Guid.NewGuid(), "Zeta", false), new AccessibleFolder(Guid.NewGuid(), "Alpha", true)]);

        var result = (await w.Handler<IQueryHandler<ListMyFoldersToolQuery, ListMyFoldersResult>>().Handle(new ListMyFoldersToolQuery(), CancellationToken.None)).Value;

        result.Folders.Select(f => (f.Name, f.CanWrite)).ShouldBe([("Alpha", true), ("Zeta", false)]);
        result.Total.ShouldBe(2);
        result.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task list_my_folders_returns_at_most_50_and_says_it_cut_the_list()
    {
        var w = new ToolsWorld(Role.Admin);
        w.Folders.ListReadableAsync(w.UserId, Role.Admin, Arg.Any<CancellationToken>())
            .Returns(Enumerable.Range(0, 60).Select(i => new AccessibleFolder(Guid.NewGuid(), $"Folder {i:00}", true)).ToList());

        var result = (await w.Handler<IQueryHandler<ListMyFoldersToolQuery, ListMyFoldersResult>>().Handle(new ListMyFoldersToolQuery(), CancellationToken.None)).Value;

        result.Folders.Count.ShouldBe(50);
        result.Total.ShouldBe(60);
        result.Truncated.ShouldBeTrue();
        result.Folders[0].Name.ShouldBe("Folder 00");
    }

    [Fact]
    public async Task list_my_folders_for_a_caller_with_no_folders_is_an_empty_list_never_everything()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Folders.ListReadableAsync(w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns([]);

        var result = (await w.Handler<IQueryHandler<ListMyFoldersToolQuery, ListMyFoldersResult>>().Handle(new ListMyFoldersToolQuery(), CancellationToken.None)).Value;

        result.Folders.ShouldBeEmpty();
        result.Total.ShouldBe(0);
    }

    [Fact]
    public async Task A_long_folder_name_is_cut_in_the_result()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Folders.ListReadableAsync(w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns([new AccessibleFolder(Guid.NewGuid(), new string('n', 400), false)]);

        var result = (await w.Handler<IQueryHandler<ListMyFoldersToolQuery, ListMyFoldersResult>>().Handle(new ListMyFoldersToolQuery(), CancellationToken.None)).Value;

        result.Folders.Single().Name.Length.ShouldBeLessThanOrEqualTo(200);
    }

    // --- search_files -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task search_files_maps_what_the_documents_module_found_without_any_other_field()
    {
        var w = new ToolsWorld(Role.Viewer);
        var document = ToolsWorld.Document(fileName: "Leave policy.pdf", status: "Processing");
        w.Documents.SearchAsync(w.UserId, Role.Viewer, "leave", null, 10, Arg.Any<CancellationToken>()).Returns(new DocumentSearchPage([document], 1));

        var result = (await w.Handler<IQueryHandler<SearchFilesToolQuery, SearchFilesResult>>().Handle(new SearchFilesToolQuery("leave", null), CancellationToken.None)).Value;

        var file = result.Files.ShouldHaveSingleItem();
        file.ShouldBe(new FileItem(document.Id, "Leave policy.pdf", document.FolderId, document.FolderName, "Processing"));
        result.Total.ShouldBe(1);
        result.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task search_files_cuts_long_names_to_the_result_limit()
    {
        var w = new ToolsWorld(Role.Viewer);
        var document = ToolsWorld.Document(fileName: new string('f', 255), folderName: new string('g', 300));
        w.Documents.SearchAsync(w.UserId, Role.Viewer, "f", null, 10, Arg.Any<CancellationToken>()).Returns(new DocumentSearchPage([document], 1));

        var result = (await w.Handler<IQueryHandler<SearchFilesToolQuery, SearchFilesResult>>().Handle(new SearchFilesToolQuery("f", null), CancellationToken.None)).Value;

        result.Files.Single().FileName.Length.ShouldBeLessThanOrEqualTo(200);
        result.Files.Single().FolderName.Length.ShouldBeLessThanOrEqualTo(200);
    }

    [Fact]
    public async Task search_files_never_returns_more_than_ten_even_if_the_documents_module_did()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Documents.SearchAsync(w.UserId, Role.Viewer, "x", null, 10, Arg.Any<CancellationToken>())
            .Returns(new DocumentSearchPage(Enumerable.Range(0, 15).Select(i => ToolsWorld.Document(fileName: $"x{i}.pdf")).ToList(), 15));

        var result = (await w.Handler<IQueryHandler<SearchFilesToolQuery, SearchFilesResult>>().Handle(new SearchFilesToolQuery("x", null), CancellationToken.None)).Value;

        result.Files.Count.ShouldBe(10);
        result.Truncated.ShouldBeTrue();
    }

    // --- get_document_info --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task get_document_info_returns_the_metadata_of_a_readable_document()
    {
        var w = new ToolsWorld(Role.Viewer);
        var document = ToolsWorld.Document(fileName: "Leave policy.pdf", status: "Ready");
        w.Documents.FindAsync(w.UserId, Role.Viewer, document.Id, Arg.Any<CancellationToken>()).Returns(document);

        var result = (await w.Handler<IQueryHandler<GetDocumentInfoToolQuery, DocumentInfoResult>>().Handle(new GetDocumentInfoToolQuery(document.Id), CancellationToken.None)).Value;

        result.ShouldBe(new DocumentInfoResult(true, document.Id, "Leave policy.pdf", document.FolderId, document.FolderName, "Ready", 2048, 6, document.UploadedAt));
    }

    [Fact]
    public async Task get_document_info_for_a_document_the_caller_cannot_see_says_only_that_it_was_not_found()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Documents.FindAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((ReadableDocument?)null);

        var result = (await w.Handler<IQueryHandler<GetDocumentInfoToolQuery, DocumentInfoResult>>().Handle(new GetDocumentInfoToolQuery(Guid.NewGuid()), CancellationToken.None)).Value;

        result.ShouldBe(new DocumentInfoResult(false));
        result.DocumentId.ShouldBeNull();
        result.FileName.ShouldBeNull();
        result.FolderId.ShouldBeNull();
        result.FolderName.ShouldBeNull();
        result.Status.ShouldBeNull();
        result.SizeBytes.ShouldBeNull();
        result.ChunkCount.ShouldBeNull();
        result.UploadedAt.ShouldBeNull();
    }

    // --- summarize_document -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task summarize_document_authorises_and_resolves_a_ready_document_without_reading_any_text()
    {
        var w = new ToolsWorld(Role.Viewer);
        var document = ToolsWorld.Document(status: "Ready");
        w.Documents.FindAsync(w.UserId, Role.Viewer, document.Id, Arg.Any<CancellationToken>()).Returns(document);

        var result = (await w.Handler<IQueryHandler<SummarizeDocumentToolQuery, SummarizeDocumentResult>>().Handle(new SummarizeDocumentToolQuery(document.Id), CancellationToken.None)).Value;

        result.ShouldBe(new SummarizeDocumentResult(true, true, document.Id, document.FileName, document.FolderId));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Processing")]
    [InlineData("Failed")]
    public async Task summarize_document_says_not_ready_for_a_document_that_is_still_being_processed_or_failed(string status)
    {
        var w = new ToolsWorld(Role.Viewer);
        var document = ToolsWorld.Document(status: status);
        w.Documents.FindAsync(w.UserId, Role.Viewer, document.Id, Arg.Any<CancellationToken>()).Returns(document);

        var result = (await w.Handler<IQueryHandler<SummarizeDocumentToolQuery, SummarizeDocumentResult>>().Handle(new SummarizeDocumentToolQuery(document.Id), CancellationToken.None)).Value;

        result.Found.ShouldBeTrue();
        result.Ready.ShouldBe(false);
    }

    [Fact]
    public async Task summarize_document_for_a_document_the_caller_cannot_see_is_only_not_found()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Documents.FindAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((ReadableDocument?)null);

        var result = (await w.Handler<IQueryHandler<SummarizeDocumentToolQuery, SummarizeDocumentResult>>().Handle(new SummarizeDocumentToolQuery(Guid.NewGuid()), CancellationToken.None)).Value;

        result.ShouldBe(new SummarizeDocumentResult(false));
    }

    // --- get_audit_stats ----------------------------------------------------------------------------------------------------------------------

    private static AuditStatistics Stats(DateTimeOffset from, DateTimeOffset to, int flags = 0) =>
        new(from, to, new TurnCounts(4, 3, 2, 1, 0), 100, 50, 777,
            Enumerable.Range(0, flags).Select(i => new FlagCount($"flag_{i}", 100 - i)).ToList(),
            new ToolCallCounts(5, new Dictionary<string, int> { ["search_files"] = 5 }), new LoginCounts(7, 2));

    [Fact]
    public async Task get_audit_stats_without_dates_covers_the_last_seven_days_up_to_now()
    {
        var w = new ToolsWorld(Role.Admin);
        w.AuditStats.GetAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(call => Stats(call.ArgAt<DateTimeOffset>(0), call.ArgAt<DateTimeOffset>(1)));

        await w.Handler<IQueryHandler<GetAuditStatsToolQuery, AuditStatistics>>().Handle(new GetAuditStatsToolQuery(null, null), CancellationToken.None);

        await w.AuditStats.Received(1).GetAsync(w.Clock.UtcNow.AddDays(-7), w.Clock.UtcNow, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task get_audit_stats_with_only_a_start_date_runs_up_to_now()
    {
        var w = new ToolsWorld(Role.Admin);
        var from = w.Clock.UtcNow.AddDays(-30);
        w.AuditStats.GetAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(call => Stats(call.ArgAt<DateTimeOffset>(0), call.ArgAt<DateTimeOffset>(1)));

        await w.Handler<IQueryHandler<GetAuditStatsToolQuery, AuditStatistics>>().Handle(new GetAuditStatsToolQuery(from, null), CancellationToken.None);

        await w.AuditStats.Received(1).GetAsync(from, w.Clock.UtcNow, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task get_audit_stats_with_only_an_end_date_looks_back_seven_days_from_it()
    {
        var w = new ToolsWorld(Role.Admin);
        var to = w.Clock.UtcNow.AddDays(-10);
        w.AuditStats.GetAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(call => Stats(call.ArgAt<DateTimeOffset>(0), call.ArgAt<DateTimeOffset>(1)));

        await w.Handler<IQueryHandler<GetAuditStatsToolQuery, AuditStatistics>>().Handle(new GetAuditStatsToolQuery(null, to), CancellationToken.None);

        await w.AuditStats.Received(1).GetAsync(to.AddDays(-7), to, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task get_audit_stats_cuts_the_top_flags_to_ten()
    {
        var w = new ToolsWorld(Role.Admin);
        w.AuditStats.GetAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(call => Stats(call.ArgAt<DateTimeOffset>(0), call.ArgAt<DateTimeOffset>(1), flags: 25));

        var result = (await w.Handler<IQueryHandler<GetAuditStatsToolQuery, AuditStatistics>>().Handle(new GetAuditStatsToolQuery(null, null), CancellationToken.None)).Value;

        result.TopFlags.Count.ShouldBe(10);
        result.TopFlags[0].Flag.ShouldBe("flag_0");
    }

    [Fact]
    public async Task get_audit_stats_run_by_anybody_but_an_admin_is_refused_by_the_pipeline_itself()
    {
        var w = new ToolsWorld(Role.Viewer);

        var result = await w.Handler<IQueryHandler<GetAuditStatsToolQuery, AuditStatistics>>().Handle(new GetAuditStatsToolQuery(null, null), CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Forbidden);
        await w.AuditStats.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
    }
}
