using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Folders;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Application.UnitTests.Folders;

/// <summary>
/// The folders the chat may search (spec 5.1 step 2, ADR-003): the same rule as every folder endpoint, so the chat can never see
/// more than the folder list shows. Acceptance criterion C13 (readable folders only) and spec component 3 (empty means nothing).
/// </summary>
public class ReadableFoldersTests
{
    private readonly FakeDb _db = new();
    private readonly FakeClock _clock = FakeClock.At2026();

    private ReadableFolders Service() => new(_db.Context);

    private Folder AddFolder(string name)
    {
        var folder = Folder.Create(name, null, Guid.NewGuid(), _clock.UtcNow).Value;
        _db.Folders.Add(folder);
        return folder;
    }

    private void Grant(Folder folder, Guid user, FolderAccessLevel level) => _db.Grants.Add(FolderGrant.Grant(folder.Id, user, level));

    [Fact]
    public async Task An_admin_may_read_every_folder_without_any_grant()
    {
        var a = AddFolder("A");
        var b = AddFolder("B");

        var ids = await Service().GetReadableFolderIdsAsync(Guid.NewGuid(), Role.Admin, CancellationToken.None);

        ids.ShouldBe([a.Id, b.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task A_manager_may_read_the_folders_with_a_read_or_a_write_grant()
    {
        var manager = Guid.NewGuid();
        var read = AddFolder("Read");
        var write = AddFolder("Write");
        AddFolder("None");
        Grant(read, manager, FolderAccessLevel.Read);
        Grant(write, manager, FolderAccessLevel.Write);

        var ids = await Service().GetReadableFolderIdsAsync(manager, Role.Manager, CancellationToken.None);

        ids.ShouldBe([read.Id, write.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task A_viewer_may_read_only_the_folders_they_were_granted()
    {
        var viewer = Guid.NewGuid();
        var granted = AddFolder("Granted");
        AddFolder("Hidden");
        Grant(granted, viewer, FolderAccessLevel.Read);

        var ids = await Service().GetReadableFolderIdsAsync(viewer, Role.Viewer, CancellationToken.None);

        ids.ShouldBe([granted.Id]);
    }

    [Fact]
    public async Task A_user_without_any_grant_gets_an_empty_list_never_everything()
    {
        AddFolder("A");
        AddFolder("B");

        (await Service().GetReadableFolderIdsAsync(Guid.NewGuid(), Role.Viewer, CancellationToken.None)).ShouldBeEmpty();
        (await Service().GetReadableFolderIdsAsync(Guid.NewGuid(), Role.Manager, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Somebody_elses_grants_do_not_count()
    {
        var folder = AddFolder("A");
        Grant(folder, Guid.NewGuid(), FolderAccessLevel.Write);

        (await Service().GetReadableFolderIdsAsync(Guid.NewGuid(), Role.Manager, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_grant_on_a_folder_that_does_not_exist_gives_nothing()
    {
        var viewer = Guid.NewGuid();
        _db.Grants.Add(FolderGrant.Grant(Guid.NewGuid(), viewer, FolderAccessLevel.Read));

        (await Service().GetReadableFolderIdsAsync(viewer, Role.Viewer, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_list_is_the_same_every_time_for_the_same_user()
    {
        var viewer = Guid.NewGuid();
        for (var i = 0; i < 6; i++)
        {
            Grant(AddFolder($"F{i}"), viewer, FolderAccessLevel.Read);
        }

        var first = await Service().GetReadableFolderIdsAsync(viewer, Role.Viewer, CancellationToken.None);
        var second = await Service().GetReadableFolderIdsAsync(viewer, Role.Viewer, CancellationToken.None);

        first.ShouldBe(second);
    }

    // --- the names (M5: the chat sends them so the AI service can resolve a folder hint; ids stay the only authority) -------------

    [Fact]
    public async Task An_admin_gets_every_folder_with_its_name()
    {
        var a = AddFolder("Circulars");
        var b = AddFolder("Policies");

        var folders = await Service().GetReadableFoldersAsync(Guid.NewGuid(), Role.Admin, CancellationToken.None);

        folders.ShouldBe([new ReadableFolder(a.Id, "Circulars"), new ReadableFolder(b.Id, "Policies")], ignoreOrder: true);
    }

    [Fact]
    public async Task A_manager_gets_the_names_of_the_folders_with_a_read_or_write_grant_and_no_other_name()
    {
        var manager = Guid.NewGuid();
        var read = AddFolder("Read me");
        var write = AddFolder("Write me");
        AddFolder("Hidden HR folder");
        Grant(read, manager, FolderAccessLevel.Read);
        Grant(write, manager, FolderAccessLevel.Write);

        var folders = await Service().GetReadableFoldersAsync(manager, Role.Manager, CancellationToken.None);

        folders.ShouldBe([new ReadableFolder(read.Id, "Read me"), new ReadableFolder(write.Id, "Write me")], ignoreOrder: true);
        folders.ShouldNotContain(f => f.Name == "Hidden HR folder");
    }

    [Fact]
    public async Task A_viewer_gets_only_the_folders_they_were_granted()
    {
        var viewer = Guid.NewGuid();
        var granted = AddFolder("Granted");
        AddFolder("Hidden");
        Grant(granted, viewer, FolderAccessLevel.Read);

        var folders = await Service().GetReadableFoldersAsync(viewer, Role.Viewer, CancellationToken.None);

        folders.ShouldBe([new ReadableFolder(granted.Id, "Granted")]);
    }

    [Fact]
    public async Task A_user_without_any_grant_gets_no_folder_names_never_everything()
    {
        AddFolder("A");
        AddFolder("B");

        (await Service().GetReadableFoldersAsync(Guid.NewGuid(), Role.Viewer, CancellationToken.None)).ShouldBeEmpty();
        (await Service().GetReadableFoldersAsync(Guid.NewGuid(), Role.Manager, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Somebody_elses_grants_give_no_names()
    {
        var folder = AddFolder("A");
        Grant(folder, Guid.NewGuid(), FolderAccessLevel.Write);

        (await Service().GetReadableFoldersAsync(Guid.NewGuid(), Role.Manager, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_named_list_has_exactly_the_ids_of_the_id_list_in_the_same_order()
    {
        var viewer = Guid.NewGuid();
        for (var i = 0; i < 6; i++)
        {
            Grant(AddFolder($"F{i}"), viewer, FolderAccessLevel.Read);
        }

        var ids = await Service().GetReadableFolderIdsAsync(viewer, Role.Viewer, CancellationToken.None);
        var named = await Service().GetReadableFoldersAsync(viewer, Role.Viewer, CancellationToken.None);

        named.Select(f => f.Id).ShouldBe(ids);
    }

    [Fact]
    public async Task The_named_list_for_an_admin_has_the_ids_of_the_id_list_in_the_same_order()
    {
        for (var i = 0; i < 6; i++)
        {
            AddFolder($"F{i}");
        }

        var ids = await Service().GetReadableFolderIdsAsync(Guid.NewGuid(), Role.Admin, CancellationToken.None);
        var named = await Service().GetReadableFoldersAsync(Guid.NewGuid(), Role.Admin, CancellationToken.None);

        named.Select(f => f.Id).ShouldBe(ids);
    }

    [Fact]
    public async Task The_chat_sees_exactly_the_folders_the_folder_list_shows()
    {
        var manager = TestCurrentUser.As(Role.Manager);
        var userId = manager.UserId!.Value;
        Grant(AddFolder("Circulars"), userId, FolderAccessLevel.Write);
        Grant(AddFolder("Policies"), userId, FolderAccessLevel.Read);
        AddFolder("HR");

        var shown = (await new ListMyFoldersQueryHandler(manager, _db.Context).Handle(new ListMyFoldersQuery(), CancellationToken.None)).Value;
        var readable = await Service().GetReadableFolderIdsAsync(userId, Role.Manager, CancellationToken.None);

        readable.ShouldBe(shown.Select(f => f.Id), ignoreOrder: true);
    }
}
