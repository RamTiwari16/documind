using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>
/// The Documents contract the tools search and look up through (M6 plan N4, N7): only documents in folders the caller may READ, an
/// unreadable document answers exactly like a missing one, <c>%</c> and <c>_</c> in a name query are plain characters, and what comes
/// back has no storage path, no uploader and no document text.
/// </summary>
public class ReadableDocumentsTests
{
    private readonly DocumentWorld _w = new();
    private readonly IFolderCatalog _folders = Substitute.For<IFolderCatalog>();
    private readonly Guid _user = Guid.NewGuid();

    private readonly Guid _readable;
    private readonly Guid _hidden = Guid.NewGuid();

    public ReadableDocumentsTests()
    {
        _readable = _w.FolderId;
        Readable(Role.Viewer, (_readable, "Public Circulars", false));
    }

    private void Readable(Role role, params (Guid Id, string Name, bool CanWrite)[] folders) =>
        _folders.ListReadableAsync(_user, role, Arg.Any<CancellationToken>())
            .Returns(folders.Select(f => new AccessibleFolder(f.Id, f.Name, f.CanWrite)).ToList());

    private ReadableDocuments Service() => new(_w.Db.Context, _folders);

    // --- search -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_search_finds_documents_in_readable_folders_only()
    {
        var mine = _w.AddDocument(name: "Leave policy.pdf");
        _w.AddDocument(folderId: _hidden, name: "Leave policy secret.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "leave", null, 10, CancellationToken.None);

        page.Documents.Select(d => d.Id).ShouldBe([mine.Id]);
        page.Total.ShouldBe(1);
        page.Documents.Single().FolderName.ShouldBe("Public Circulars");
    }

    [Fact]
    public async Task A_caller_who_can_read_nothing_finds_nothing_never_everything()
    {
        Readable(Role.Viewer);
        _w.AddDocument(name: "Leave policy.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "leave", null, 10, CancellationToken.None);

        page.Documents.ShouldBeEmpty();
        page.Total.ShouldBe(0);
    }

    [Fact]
    public async Task The_name_match_ignores_case()
    {
        var document = _w.AddDocument(name: "Leave Policy.pdf");

        var upper = await Service().SearchAsync(_user, Role.Viewer, "LEAVE POLICY", null, 10, CancellationToken.None);
        var lower = await Service().SearchAsync(_user, Role.Viewer, "leave policy", null, 10, CancellationToken.None);

        upper.Documents.Select(d => d.Id).ShouldBe([document.Id]);
        lower.Documents.Select(d => d.Id).ShouldBe([document.Id]);
    }

    [Fact]
    public async Task A_percent_sign_in_the_query_is_a_plain_character_and_not_a_wildcard()
    {
        var literal = _w.AddDocument(name: "Discount 50% off.pdf");
        _w.AddDocument(name: "Leave policy.pdf");
        _w.AddDocument(name: "Notice period.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "%", null, 10, CancellationToken.None);

        page.Documents.Select(d => d.Id).ShouldBe([literal.Id]);
    }

    [Fact]
    public async Task An_underscore_in_the_query_is_a_plain_character_and_not_a_single_character_wildcard()
    {
        var literal = _w.AddDocument(name: "final_draft.pdf");
        _w.AddDocument(name: "final draft.pdf");
        _w.AddDocument(name: "finalXdraft.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "_", null, 10, CancellationToken.None);

        page.Documents.Select(d => d.Id).ShouldBe([literal.Id]);
    }

    [Fact]
    public async Task A_bracket_in_the_query_is_a_plain_character()
    {
        var literal = _w.AddDocument(name: "Form [A].pdf");
        _w.AddDocument(name: "Form A.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "[a]", null, 10, CancellationToken.None);

        page.Documents.Select(d => d.Id).ShouldBe([literal.Id]);
    }

    [Fact]
    public async Task A_folder_filter_narrows_the_search_to_that_readable_folder()
    {
        var second = Guid.NewGuid();
        Readable(Role.Viewer, (_readable, "Public Circulars", false), (second, "HR", false));
        _w.AddDocument(name: "Leave in circulars.pdf");
        var inSecond = _w.AddDocument(folderId: second, name: "Leave in hr.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "leave", second, 10, CancellationToken.None);

        page.Documents.Select(d => d.Id).ShouldBe([inSecond.Id]);
    }

    [Fact]
    public async Task A_folder_filter_naming_a_folder_the_caller_cannot_read_gives_the_same_empty_answer_as_a_folder_that_does_not_exist()
    {
        _w.AddDocument(folderId: _hidden, name: "Leave policy secret.pdf");

        var unreadable = await Service().SearchAsync(_user, Role.Viewer, "leave", _hidden, 10, CancellationToken.None);
        var missing = await Service().SearchAsync(_user, Role.Viewer, "leave", Guid.NewGuid(), 10, CancellationToken.None);

        unreadable.Documents.ShouldBeEmpty();
        missing.Documents.ShouldBeEmpty();
        unreadable.Total.ShouldBe(missing.Total);
        unreadable.Total.ShouldBe(0);
    }

    [Fact]
    public async Task A_search_returns_at_most_the_asked_number_and_counts_all_the_matches()
    {
        for (var i = 0; i < 14; i++)
        {
            _w.AddDocument(name: $"Report {i:00}.pdf");
        }

        var page = await Service().SearchAsync(_user, Role.Viewer, "report", null, 10, CancellationToken.None);

        page.Documents.Count.ShouldBe(10);
        page.Total.ShouldBe(14);
        page.Documents.Select(d => d.FileName).ShouldBe(page.Documents.Select(d => d.FileName).Order(StringComparer.Ordinal), "a stable order");
    }

    [Fact]
    public async Task A_document_that_is_not_ready_is_found_with_its_status()
    {
        var processing = _w.AddDocument(DocumentStatus.Processing, name: "Scan.pdf");

        var page = await Service().SearchAsync(_user, Role.Viewer, "scan", null, 10, CancellationToken.None);

        var hit = page.Documents.Single();
        hit.Id.ShouldBe(processing.Id);
        hit.Status.ShouldBe("Processing");
        hit.IsReady.ShouldBeFalse();
    }

    // --- find one ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_readable_document_is_found_with_its_metadata()
    {
        var document = _w.AddDocument(name: "Leave policy.pdf");

        var found = await Service().FindAsync(_user, Role.Viewer, document.Id, CancellationToken.None);

        found.ShouldNotBeNull();
        found.Id.ShouldBe(document.Id);
        found.FileName.ShouldBe("Leave policy.pdf");
        found.FolderId.ShouldBe(_readable);
        found.FolderName.ShouldBe("Public Circulars");
        found.Status.ShouldBe("Ready");
        found.IsReady.ShouldBeTrue();
        found.SizeBytes.ShouldBe(document.SizeBytes);
        found.ChunkCount.ShouldBe(6);
        found.UploadedAt.ShouldBe(document.CreatedAt);
    }

    [Fact]
    public async Task A_document_in_a_folder_the_caller_cannot_read_is_exactly_as_absent_as_one_that_does_not_exist()
    {
        var hidden = _w.AddDocument(folderId: _hidden);

        var unreadable = await Service().FindAsync(_user, Role.Viewer, hidden.Id, CancellationToken.None);
        var missing = await Service().FindAsync(_user, Role.Viewer, Guid.NewGuid(), CancellationToken.None);

        unreadable.ShouldBeNull();
        missing.ShouldBeNull();
    }

    [Fact]
    public async Task Taking_a_folder_grant_away_takes_effect_on_the_very_next_lookup()
    {
        var document = _w.AddDocument();
        (await Service().FindAsync(_user, Role.Viewer, document.Id, CancellationToken.None)).ShouldNotBeNull();

        Readable(Role.Viewer);

        (await Service().FindAsync(_user, Role.Viewer, document.Id, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public void What_comes_back_has_no_storage_path_no_uploader_no_hash_and_no_text()
    {
        string[] forbidden = ["StoragePath", "Path", "UploadedBy", "Uploader", "ContentHash", "Hash", "Text", "Content", "Chunks", "Email", "InjectionFlagged", "ErrorCode"];

        var names = typeof(DocuMind.Application.Contracts.Documents.ReadableDocument).GetProperties().Select(p => p.Name)
            .Where(name => forbidden.Contains(name, StringComparer.OrdinalIgnoreCase));

        names.ShouldBeEmpty();
    }
}
