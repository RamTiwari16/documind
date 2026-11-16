using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>The Documents contract the chat uses to re-check citations (ADR-011).</summary>
public class DocumentCatalogTests
{
    private readonly DocumentWorld _w = new();

    [Fact]
    public async Task It_returns_the_folder_of_every_existing_document_asked_for()
    {
        var otherFolder = Guid.NewGuid();
        var first = _w.AddDocument();
        var second = _w.AddDocument(folderId: otherFolder);
        _w.AddDocument(); // not asked for

        var folders = await new DocumentCatalog(_w.Db.Context).GetFolderIdsAsync([first.Id, second.Id], CancellationToken.None);

        folders.Count.ShouldBe(2);
        folders[first.Id].ShouldBe(_w.FolderId);
        folders[second.Id].ShouldBe(otherFolder);
    }

    [Fact]
    public async Task A_document_that_does_not_exist_is_simply_absent()
    {
        var known = _w.AddDocument();
        var unknown = Guid.NewGuid();

        var folders = await new DocumentCatalog(_w.Db.Context).GetFolderIdsAsync([known.Id, unknown], CancellationToken.None);

        folders.ContainsKey(unknown).ShouldBeFalse();
        folders.ContainsKey(known.Id).ShouldBeTrue();
    }

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    [InlineData(DocumentStatus.Failed)]
    public async Task A_document_that_is_not_ready_still_has_its_folder_but_is_listed_as_not_ready(DocumentStatus status)
    {
        var notReady = _w.AddDocument(status);
        var ready = _w.AddDocument();
        var catalog = new DocumentCatalog(_w.Db.Context);

        var folders = await catalog.GetFolderIdsAsync([notReady.Id, ready.Id], CancellationToken.None);
        var notReadyIds = await catalog.GetNotReadyIdsAsync([notReady.Id, ready.Id, Guid.NewGuid()], CancellationToken.None);

        folders.ContainsKey(notReady.Id).ShouldBeTrue();
        notReadyIds.ShouldBe([notReady.Id]);
    }

    [Fact]
    public async Task Asking_which_are_not_ready_with_nothing_returns_nothing()
    {
        (await new DocumentCatalog(_w.Db.Context).GetNotReadyIdsAsync([], CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Asking_for_nothing_returns_nothing_without_touching_the_database()
    {
        var folders = await new DocumentCatalog(_w.Db.Context).GetFolderIdsAsync([], CancellationToken.None);

        folders.ShouldBeEmpty();
    }
}
