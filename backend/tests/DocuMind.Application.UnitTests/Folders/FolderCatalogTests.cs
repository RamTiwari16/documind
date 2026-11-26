using DocuMind.Application.Folders;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Application.UnitTests.Folders;

/// <summary>The folders a user may read, with whether they may write (the <c>list_my_folders</c> tool, M6 plan N4): the same rule as every folder endpoint (ADR-003).</summary>
public class FolderCatalogTests
{
    private readonly FakeDb _db = new();
    private readonly FakeClock _clock = FakeClock.At2026();

    private FolderCatalog Service() => new(_db.Context);

    private Folder AddFolder(string name)
    {
        var folder = Folder.Create(name, null, Guid.NewGuid(), _clock.UtcNow).Value;
        _db.Folders.Add(folder);
        return folder;
    }

    private void Grant(Folder folder, Guid user, FolderAccessLevel level) => _db.Grants.Add(FolderGrant.Grant(folder.Id, user, level));

    [Fact]
    public async Task An_admin_reads_and_writes_every_folder_without_any_grant()
    {
        AddFolder("A");
        AddFolder("B");

        var folders = await Service().ListReadableAsync(Guid.NewGuid(), Role.Admin, CancellationToken.None);

        folders.Select(f => f.Name).ShouldBe(["A", "B"], ignoreOrder: true);
        folders.ShouldAllBe(f => f.CanWrite);
    }

    [Fact]
    public async Task A_manager_sees_the_granted_folders_and_can_write_only_where_the_grant_says_so()
    {
        var manager = Guid.NewGuid();
        var read = AddFolder("Read");
        var write = AddFolder("Write");
        AddFolder("None");
        Grant(read, manager, FolderAccessLevel.Read);
        Grant(write, manager, FolderAccessLevel.Write);

        var folders = await Service().ListReadableAsync(manager, Role.Manager, CancellationToken.None);

        folders.Select(f => (f.Name, f.CanWrite)).ShouldBe([("Read", false), ("Write", true)], ignoreOrder: true);
    }

    [Fact]
    public async Task A_viewer_never_writes_even_with_a_write_grant_on_record()
    {
        var viewer = Guid.NewGuid();
        var folder = AddFolder("Granted");
        Grant(folder, viewer, FolderAccessLevel.Write);

        var folders = await Service().ListReadableAsync(viewer, Role.Viewer, CancellationToken.None);

        folders.ShouldHaveSingleItem().CanWrite.ShouldBeFalse();
    }

    [Fact]
    public async Task Somebody_elses_grant_gives_nothing_and_no_grant_means_an_empty_list_never_everything()
    {
        var folder = AddFolder("Secret");
        Grant(folder, Guid.NewGuid(), FolderAccessLevel.Read);

        var folders = await Service().ListReadableAsync(Guid.NewGuid(), Role.Viewer, CancellationToken.None);

        folders.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_user_always_gets_the_folders_in_the_same_order()
    {
        var viewer = Guid.NewGuid();
        foreach (var name in new[] { "C", "A", "B" })
        {
            Grant(AddFolder(name), viewer, FolderAccessLevel.Read);
        }

        var first = await Service().ListReadableAsync(viewer, Role.Viewer, CancellationToken.None);
        var second = await Service().ListReadableAsync(viewer, Role.Viewer, CancellationToken.None);

        first.ShouldBe(second);
    }
}
