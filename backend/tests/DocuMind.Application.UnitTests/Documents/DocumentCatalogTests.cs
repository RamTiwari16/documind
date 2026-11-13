using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;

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

    [Fact]
    public async Task Asking_for_nothing_returns_nothing_without_touching_the_database()
    {
        var folders = await new DocumentCatalog(_w.Db.Context).GetFolderIdsAsync([], CancellationToken.None);

        folders.ShouldBeEmpty();
    }
}
