using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Folders;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Application.UnitTests.Folders;

/// <summary>Acceptance criteria A7 and A9 (folder events): who sees which folders and how grants are replaced.</summary>
public class FolderHandlerTests
{
    private readonly FakeDb _db = new();
    private readonly RecordingAuditTrail _audit = new();
    private readonly FakeClock _clock = FakeClock.At2026();
    private readonly IUserDirectory _users = Substitute.For<IUserDirectory>();

    private Folder AddFolder(string name)
    {
        var folder = Folder.Create(name, $"{name} docs", Guid.NewGuid(), _clock.UtcNow).Value;
        _db.Folders.Add(folder);
        return folder;
    }

    private void Grant(Folder folder, Guid user, FolderAccessLevel level) =>
        _db.Grants.Add(FolderGrant.Grant(folder.Id, user, level));

    // --- GET /api/folders -------------------------------------------------------------------------------------------

    private Task<Result<IReadOnlyList<FolderSummary>>> ListMine(TestCurrentUser user) =>
        new ListMyFoldersQueryHandler(user, _db.Context).Handle(new ListMyFoldersQuery(), CancellationToken.None);

    [Fact]
    public async Task An_admin_sees_every_folder_and_can_write_to_all_of_them_sorted_by_name()
    {
        AddFolder("Policies");
        AddFolder("Circulars");

        var result = await ListMine(TestCurrentUser.As(Role.Admin));

        result.Value.Select(f => f.Name).ShouldBe(["Circulars", "Policies"]);
        result.Value.ShouldAllBe(f => f.CanWrite);
    }

    [Fact]
    public async Task A_manager_sees_only_granted_folders_and_can_write_only_where_granted_write()
    {
        var manager = TestCurrentUser.As(Role.Manager);
        var circulars = AddFolder("Circulars");
        var policies = AddFolder("Policies");
        AddFolder("HR");
        Grant(circulars, manager.UserId!.Value, FolderAccessLevel.Write);
        Grant(policies, manager.UserId!.Value, FolderAccessLevel.Read);

        var result = await ListMine(manager);

        result.Value.Select(f => (f.Name, f.CanWrite)).ShouldBe([("Circulars", true), ("Policies", false)]);
    }

    [Fact]
    public async Task A_viewer_never_gets_canWrite_even_with_a_leftover_write_grant()
    {
        var viewer = TestCurrentUser.As(Role.Viewer);
        var circulars = AddFolder("Circulars");
        Grant(circulars, viewer.UserId!.Value, FolderAccessLevel.Write);

        var result = await ListMine(viewer);

        var folder = result.Value.ShouldHaveSingleItem();
        folder.CanWrite.ShouldBeFalse();
    }

    [Fact]
    public async Task A_user_without_any_grant_gets_an_empty_list_never_all_folders()
    {
        AddFolder("Circulars");
        AddFolder("HR");

        var result = await ListMine(TestCurrentUser.As(Role.Viewer));

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeEmpty();
    }

    [Fact]
    public async Task Other_users_grants_do_not_leak_into_my_list()
    {
        var circulars = AddFolder("Circulars");
        Grant(circulars, Guid.NewGuid(), FolderAccessLevel.Write);

        var result = await ListMine(TestCurrentUser.As(Role.Manager));

        result.Value.ShouldBeEmpty();
    }

    // --- GET /api/folders/{id} --------------------------------------------------------------------------------------

    private readonly IFolderAccessService _access = Substitute.For<IFolderAccessService>();

    private Task<Result<FolderDetail>> GetFolder(TestCurrentUser user, Guid id) =>
        new GetFolderQueryHandler(user, _access, _db.Context).Handle(new GetFolderQuery(id), CancellationToken.None);

    [Fact]
    public async Task A_readable_folder_is_returned_with_the_callers_write_flag()
    {
        var folder = AddFolder("Circulars");
        var user = TestCurrentUser.As(Role.Manager);
        _access.GetAccessAsync(user.UserId!.Value, Role.Manager, folder.Id, Arg.Any<CancellationToken>())
            .Returns(new FolderAccessResult(true, new FolderAccess(CanRead: true, CanWrite: false)));

        var result = await GetFolder(user, folder.Id);

        result.Value.ShouldBe(new FolderDetail(folder.Id, "Circulars", "Circulars docs", false, folder.CreatedAt));
    }

    [Fact]
    public async Task An_unreadable_folder_and_a_missing_folder_give_the_identical_not_found()
    {
        var hidden = AddFolder("HR");
        var user = TestCurrentUser.As(Role.Viewer);
        _access.GetAccessAsync(user.UserId!.Value, Role.Viewer, hidden.Id, Arg.Any<CancellationToken>())
            .Returns(new FolderAccessResult(true, FolderAccess.None));
        var missing = Guid.NewGuid();
        _access.GetAccessAsync(user.UserId!.Value, Role.Viewer, missing, Arg.Any<CancellationToken>())
            .Returns(new FolderAccessResult(false, FolderAccess.None));

        var forbidden = await GetFolder(user, hidden.Id);
        var absent = await GetFolder(user, missing);

        forbidden.Error.ShouldBe(FolderErrors.NotFound);
        absent.Error.ShouldBe(forbidden.Error);
    }

    // --- POST /api/folders ------------------------------------------------------------------------------------------

    private readonly TestCurrentUser _admin = TestCurrentUser.As(Role.Admin);

    private Task<Result<FolderSummary>> Create(string name, string? description = null) =>
        new CreateFolderCommandHandler(_admin, _db.Context, _audit, _clock)
            .Handle(new CreateFolderCommand(name, description), CancellationToken.None);

    [Fact]
    public async Task Creating_a_folder_stores_it_audits_it_and_saves_once()
    {
        var result = await Create("  RBI Circulars ", "Public circulars");

        result.Value.Name.ShouldBe("RBI Circulars");
        result.Value.CanWrite.ShouldBeTrue();
        var stored = _db.Folders.ShouldHaveSingleItem();
        stored.CreatedBy.ShouldBe(_admin.UserId!.Value);
        stored.CreatedAt.ShouldBe(_clock.UtcNow);
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.FolderCreated);
        entry.UserId.ShouldBe(_admin.UserId);
        entry.ResourceType.ShouldBe("Folder");
        entry.ResourceId.ShouldBe(stored.Id.ToString());
        _db.SaveCalls.ShouldBe(1);
    }

    [Theory]
    [InlineData("Circulars")]
    [InlineData("circulars")]
    [InlineData("  CIRCULARS  ")]
    public async Task A_duplicate_name_is_a_conflict_whatever_the_casing_or_padding(string name)
    {
        AddFolder("Circulars");

        var result = await Create(name);

        result.Error.ShouldBe(FolderErrors.NameTaken);
        _db.Folders.Count.ShouldBe(1);
        _audit.Entries.ShouldBeEmpty();
        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task An_invalid_name_is_reported_as_a_validation_error()
    {
        var result = await Create("   ");

        result.Error.Type.ShouldBe(ErrorType.Validation);
        _db.Folders.ShouldBeEmpty();
    }

    // --- GET /api/folders/{id}/permissions ----------------------------------------------------------------------------

    [Fact]
    public async Task The_permission_list_joins_grants_with_user_details()
    {
        var folder = AddFolder("Circulars");
        var manager = new UserSummary(Guid.NewGuid(), "m@example.com", "Mina", Role.Manager);
        Grant(folder, manager.Id, FolderAccessLevel.Write);
        Grant(AddFolder("Other"), Guid.NewGuid(), FolderAccessLevel.Read);
        _users.FindByIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns([manager]);

        var result = await new GetFolderPermissionsQueryHandler(_db.Context, _users)
            .Handle(new GetFolderPermissionsQuery(folder.Id), CancellationToken.None);

        result.Value.ShouldBe([new FolderGrantEntry(manager.Id, "m@example.com", "Mina", Role.Manager, FolderAccessLevel.Write)]);
    }

    [Fact]
    public async Task The_permission_list_of_an_unknown_folder_is_not_found()
    {
        var result = await new GetFolderPermissionsQueryHandler(_db.Context, _users)
            .Handle(new GetFolderPermissionsQuery(Guid.NewGuid()), CancellationToken.None);

        result.Error.ShouldBe(FolderErrors.NotFound);
    }

    // --- PUT /api/folders/{id}/permissions ----------------------------------------------------------------------------

    private Task<Result> SetPermissions(Guid folderId, params GrantRequest[] grants) =>
        new SetFolderPermissionsCommandHandler(_db.Context, _users, _audit, _admin)
            .Handle(new SetFolderPermissionsCommand(folderId, grants), CancellationToken.None);

    private UserSummary GivenUser(Role role)
    {
        var user = new UserSummary(Guid.NewGuid(), $"{role}@example.com", $"{role} User", role);
        _users.FindByIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var wanted = call.Arg<IReadOnlyCollection<Guid>>();
            return (IReadOnlyList<UserSummary>)_known.Where(u => wanted.Contains(u.Id)).ToList();
        });
        _known.Add(user);
        return user;
    }

    private readonly List<UserSummary> _known = [];

    [Fact]
    public async Task Setting_permissions_creates_the_new_grants_and_audits_the_change_atomically()
    {
        var folder = AddFolder("Circulars");
        var manager = GivenUser(Role.Manager);
        var viewer = GivenUser(Role.Viewer);

        var result = await SetPermissions(
            folder.Id, new GrantRequest(manager.Id, FolderAccessLevel.Write), new GrantRequest(viewer.Id, FolderAccessLevel.Read));

        result.IsSuccess.ShouldBeTrue();
        _db.Grants.Select(g => (g.UserId, g.Access)).ShouldBe(
            [(manager.Id, FolderAccessLevel.Write), (viewer.Id, FolderAccessLevel.Read)], ignoreOrder: true);
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.FolderPermissionsChanged);
        entry.ResourceType.ShouldBe("Folder");
        entry.ResourceId.ShouldBe(folder.Id.ToString());
        entry.UserId.ShouldBe(_admin.UserId);
        entry.Details.ShouldNotBeNull().ShouldContain("added=2");
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Setting_permissions_replaces_the_whole_set_so_unlisted_users_lose_access()
    {
        var folder = AddFolder("Circulars");
        var keep = GivenUser(Role.Manager);
        var drop = GivenUser(Role.Viewer);
        var change = GivenUser(Role.Manager);
        Grant(folder, keep.Id, FolderAccessLevel.Read);
        Grant(folder, drop.Id, FolderAccessLevel.Read);
        Grant(folder, change.Id, FolderAccessLevel.Read);

        var result = await SetPermissions(
            folder.Id, new GrantRequest(keep.Id, FolderAccessLevel.Read), new GrantRequest(change.Id, FolderAccessLevel.Write));

        result.IsSuccess.ShouldBeTrue();
        _db.Grants.Select(g => (g.UserId, g.Access)).ShouldBe(
            [(keep.Id, FolderAccessLevel.Read), (change.Id, FolderAccessLevel.Write)], ignoreOrder: true);
        var details = _audit.Entries.Single().Details.ShouldNotBeNull();
        details.ShouldContain("removed=1");
        details.ShouldContain("changed=1");
    }

    [Fact]
    public async Task An_empty_list_removes_every_grant_of_that_folder_only()
    {
        var folder = AddFolder("Circulars");
        var other = AddFolder("Policies");
        var user = GivenUser(Role.Viewer);
        Grant(folder, user.Id, FolderAccessLevel.Read);
        Grant(other, user.Id, FolderAccessLevel.Read);

        var result = await SetPermissions(folder.Id);

        result.IsSuccess.ShouldBeTrue();
        _db.Grants.ShouldHaveSingleItem().FolderId.ShouldBe(other.Id);
    }

    [Fact]
    public async Task Setting_the_permissions_that_already_exist_changes_nothing_and_audits_nothing()
    {
        var folder = AddFolder("Circulars");
        var user = GivenUser(Role.Manager);
        Grant(folder, user.Id, FolderAccessLevel.Write);

        var result = await SetPermissions(folder.Id, new GrantRequest(user.Id, FolderAccessLevel.Write));

        result.IsSuccess.ShouldBeTrue();
        _audit.Entries.ShouldBeEmpty();
        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Permissions_of_an_unknown_folder_are_not_found()
    {
        var result = await SetPermissions(Guid.NewGuid());

        result.Error.ShouldBe(FolderErrors.NotFound);
        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Granting_access_to_a_user_that_does_not_exist_is_rejected_and_nothing_is_saved()
    {
        var folder = AddFolder("Circulars");
        GivenUser(Role.Manager);
        var ghost = Guid.NewGuid();

        var result = await SetPermissions(folder.Id, new GrantRequest(ghost, FolderAccessLevel.Read));

        result.Error.Type.ShouldBe(ErrorType.Validation);
        result.Error.Code.ShouldBe("Folder.UnknownUser");
        result.Error.Description.ShouldContain(ghost.ToString());
        _db.Grants.ShouldBeEmpty();
        _db.SaveCalls.ShouldBe(0);
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Write_access_cannot_be_granted_to_a_viewer()
    {
        var folder = AddFolder("Circulars");
        var viewer = GivenUser(Role.Viewer);

        var result = await SetPermissions(folder.Id, new GrantRequest(viewer.Id, FolderAccessLevel.Write));

        result.Error.Code.ShouldBe("Folder.WriteNotAllowedForRole");
        _db.Grants.ShouldBeEmpty();
        _db.SaveCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData(Role.Manager)]
    [InlineData(Role.Admin)]
    public async Task Write_access_can_be_granted_to_managers_and_admins(Role role)
    {
        var folder = AddFolder("Circulars");
        var user = GivenUser(role);

        var result = await SetPermissions(folder.Id, new GrantRequest(user.Id, FolderAccessLevel.Write));

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task The_permission_audit_row_holds_ids_and_counts_but_no_email_addresses()
    {
        var folder = AddFolder("Circulars");
        var user = GivenUser(Role.Manager);

        await SetPermissions(folder.Id, new GrantRequest(user.Id, FolderAccessLevel.Read));

        var details = _audit.Entries.Single().Details.ShouldNotBeNull();
        details.ShouldContain(user.Id.ToString());
        details.ShouldNotContain("@");
    }

    // --- IFolderAccessService -------------------------------------------------------------------------------------------

    private FolderAccessService Access() => new(_db.Context);

    [Fact]
    public async Task Access_to_a_folder_that_does_not_exist_is_reported_as_missing()
    {
        var result = await Access().GetAccessAsync(Guid.NewGuid(), Role.Admin, Guid.NewGuid(), CancellationToken.None);

        result.Exists.ShouldBeFalse();
        result.Access.ShouldBe(FolderAccess.None);
    }

    [Theory]
    [InlineData(Role.Admin, null, true, true)]
    [InlineData(Role.Manager, null, false, false)]
    [InlineData(Role.Manager, FolderAccessLevel.Read, true, false)]
    [InlineData(Role.Manager, FolderAccessLevel.Write, true, true)]
    [InlineData(Role.Viewer, null, false, false)]
    [InlineData(Role.Viewer, FolderAccessLevel.Read, true, false)]
    [InlineData(Role.Viewer, FolderAccessLevel.Write, true, false)]
    public async Task Access_combines_the_role_with_the_callers_own_grant(
        Role role, FolderAccessLevel? grant, bool canRead, bool canWrite)
    {
        var folder = AddFolder("Circulars");
        var userId = Guid.NewGuid();
        if (grant is not null)
        {
            Grant(folder, userId, grant.Value);
        }

        var result = await Access().GetAccessAsync(userId, role, folder.Id, CancellationToken.None);

        result.Exists.ShouldBeTrue();
        result.Access.ShouldBe(new FolderAccess(canRead, canWrite));
    }

    [Fact]
    public async Task Someone_elses_grant_or_a_grant_on_another_folder_gives_no_access()
    {
        var folder = AddFolder("Circulars");
        var other = AddFolder("Policies");
        var me = Guid.NewGuid();
        Grant(folder, Guid.NewGuid(), FolderAccessLevel.Write);
        Grant(other, me, FolderAccessLevel.Write);

        var result = await Access().GetAccessAsync(me, Role.Manager, folder.Id, CancellationToken.None);

        result.Access.ShouldBe(FolderAccess.None);
    }
}
