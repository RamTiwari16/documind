using DocuMind.Api.Folders;
using DocuMind.Application.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criterion A7 (behaviour; the 401/403/200 matrix is in AccessMatrixTests).</summary>
public class FolderEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;
    private ApiClient Client => _world.Client;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<List<FolderSummary>> FoldersOf(string token) =>
        await ApiClient.ReadAsync<List<FolderSummary>>(await Client.GetAsync("/api/folders", token));

    private async Task<Guid> NewFolderAsync()
    {
        var response = await Client.PostAsync("/api/folders", new CreateFolderRequest($"Folder {Guid.NewGuid():N}", "test"), _world.Admin.Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await ApiClient.ReadAsync<FolderSummary>(response)).Id;
    }

    private Task<HttpResponseMessage> SetGrants(Guid folder, params GrantDto[] grants) =>
        Client.PutAsync($"/api/folders/{folder}/permissions", new SetPermissionsRequest(grants), _world.Admin.Token);

    // --- GET /api/folders (mine) ------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Each_role_sees_exactly_its_folders_with_the_right_canWrite_flag()
    {
        var admin = await FoldersOf(_world.Admin.Token);
        var manager = await FoldersOf(_world.Manager.Token);
        var viewer = await FoldersOf(_world.Viewer.Token);

        admin.Select(f => f.Name).ShouldContain("Internal Policies");
        admin.ShouldAllBe(f => f.CanWrite);
        manager.Select(f => (f.Name, f.CanWrite)).ShouldBe([("Internal Policies", false), ("Public Circulars", true)]);
        viewer.Select(f => (f.Name, f.CanWrite)).ShouldBe([("Public Circulars", false)]);
    }

    [SqlServerFact]
    public async Task A_new_user_without_any_grant_sees_no_folders_not_all_of_them()
    {
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager, password);
        var token = await Client.TokenForAsync(user.Email, password);

        (await FoldersOf(token)).ShouldBeEmpty();
    }

    // --- POST /api/folders ------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Creating_a_folder_returns_201_with_a_location_and_the_folder_is_listed()
    {
        var name = $"RBI {Guid.NewGuid():N}";

        var response = await Client.PostAsync("/api/folders", new CreateFolderRequest($"  {name}  ", "Public"), _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = await ApiClient.ReadAsync<FolderSummary>(response);
        created.Name.ShouldBe(name);
        response.Headers.Location!.ToString().ShouldBe($"/api/folders/{created.Id}");
        (await FoldersOf(_world.Admin.Token)).ShouldContain(f => f.Id == created.Id);
    }

    [SqlServerTheory]
    [InlineData("Public Circulars")]
    [InlineData("public circulars")]
    [InlineData("  PUBLIC CIRCULARS ")]
    public async Task A_duplicate_folder_name_in_any_casing_is_a_409(string name)
    {
        var response = await Client.PostAsync("/api/folders", new CreateFolderRequest(name, null), _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [SqlServerTheory]
    [InlineData("""{"name":""}""")]
    [InlineData("""{"name":"   "}""")]
    [InlineData("""{}""")]
    public async Task A_folder_without_a_name_is_a_400(string json)
    {
        var response = await Client.SendAsync(HttpMethod.Post, "/api/folders", json, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerFact]
    public async Task A_folder_name_over_100_characters_is_a_400()
    {
        var response = await Client.PostAsync("/api/folders", new CreateFolderRequest(new string('x', 101), null), _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // --- GET /api/folders/{id} --------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_folder_the_caller_cannot_read_and_a_folder_that_does_not_exist_are_indistinguishable()
    {
        var hidden = await Client.GetAsync($"/api/folders/{_world.PoliciesId}", _world.Viewer.Token);
        var missing = await Client.GetAsync($"/api/folders/{Guid.NewGuid()}", _world.Viewer.Token);

        hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var hiddenBody = await ApiClient.ReadJsonAsync(hidden);
        var missingBody = await ApiClient.ReadJsonAsync(missing);
        hiddenBody.GetProperty("code").GetString().ShouldBe(missingBody.GetProperty("code").GetString());
        hiddenBody.GetProperty("detail").GetString().ShouldBe(missingBody.GetProperty("detail").GetString());
        hiddenBody.GetProperty("title").GetString().ShouldBe(missingBody.GetProperty("title").GetString());
    }

    [SqlServerFact]
    public async Task A_folder_detail_carries_the_callers_write_flag()
    {
        var asManager = await ApiClient.ReadAsync<FolderDetail>(await Client.GetAsync($"/api/folders/{_world.CircularsId}", _world.Manager.Token));
        var asViewer = await ApiClient.ReadAsync<FolderDetail>(await Client.GetAsync($"/api/folders/{_world.CircularsId}", _world.Viewer.Token));

        asManager.CanWrite.ShouldBeTrue();
        asViewer.CanWrite.ShouldBeFalse();
        asViewer.Name.ShouldBe("Public Circulars");
    }

    [SqlServerFact]
    public async Task A_route_id_that_is_not_a_guid_is_a_404()
    {
        (await Client.GetAsync("/api/folders/not-a-guid", _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // --- permissions ----------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task The_permission_list_shows_who_has_which_access_with_their_details()
    {
        var response = await Client.GetAsync($"/api/folders/{_world.CircularsId}/permissions", _world.Admin.Token);

        var entries = await ApiClient.ReadAsync<List<FolderGrantEntry>>(response);
        entries.Select(e => (e.Email, e.Access, e.Role)).ShouldBe(
            [(ApiFactory.ManagerEmail, FolderAccessLevel.Write, Role.Manager), (ApiFactory.ViewerEmail, FolderAccessLevel.Read, Role.Viewer)]);
    }

    [SqlServerFact]
    public async Task The_permissions_of_an_unknown_folder_are_a_404()
    {
        (await Client.GetAsync($"/api/folders/{Guid.NewGuid()}/permissions", _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SetGrants(Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerFact]
    public async Task Granting_read_makes_the_folder_appear_and_removing_the_grant_hides_it_again_at_once()
    {
        var password = TestSecrets.Password();
        var viewer = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);
        var token = await Client.TokenForAsync(viewer.Email, password);
        var folder = await NewFolderAsync();
        (await Client.GetAsync($"/api/folders/{folder}", token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await SetGrants(folder, new GrantDto(viewer.Id, FolderAccessLevel.Read))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await FoldersOf(token)).ShouldContain(f => f.Id == folder);
        (await Client.GetAsync($"/api/folders/{folder}", token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await SetGrants(folder)).StatusCode.ShouldBe(HttpStatusCode.NoContent); // empty set = remove everyone
        (await FoldersOf(token)).ShouldNotContain(f => f.Id == folder);
        (await Client.GetAsync($"/api/folders/{folder}", token)).StatusCode.ShouldBe(HttpStatusCode.NotFound); // same token, no re-login
    }

    [SqlServerFact]
    public async Task Setting_permissions_replaces_the_set_updates_levels_and_removes_the_unlisted()
    {
        var folder = await NewFolderAsync();
        var a = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager);
        var b = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager);
        var c = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer);
        await SetGrants(folder, new GrantDto(a.Id, FolderAccessLevel.Read), new GrantDto(b.Id, FolderAccessLevel.Write), new GrantDto(c.Id, FolderAccessLevel.Read));

        await SetGrants(folder, new GrantDto(a.Id, FolderAccessLevel.Write), new GrantDto(c.Id, FolderAccessLevel.Read));

        var entries = await ApiClient.ReadAsync<List<FolderGrantEntry>>(await Client.GetAsync($"/api/folders/{folder}/permissions", _world.Admin.Token));
        entries.Select(e => (e.UserId, e.Access)).ShouldBe(
            [(a.Id, FolderAccessLevel.Write), (c.Id, FolderAccessLevel.Read)], ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task Granting_write_to_a_viewer_is_rejected_and_nothing_changes()
    {
        var folder = await NewFolderAsync();
        var viewer = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer);

        var response = await SetGrants(folder, new GrantDto(viewer.Id, FolderAccessLevel.Write));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("Folder.WriteNotAllowedForRole");
        (await ApiClient.ReadAsync<List<FolderGrantEntry>>(await Client.GetAsync($"/api/folders/{folder}/permissions", _world.Admin.Token))).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task Granting_access_to_a_user_that_does_not_exist_is_rejected()
    {
        var folder = await NewFolderAsync();

        var response = await SetGrants(folder, new GrantDto(Guid.NewGuid(), FolderAccessLevel.Read));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("Folder.UnknownUser");
    }

    [SqlServerFact]
    public async Task The_same_user_twice_in_one_request_is_rejected()
    {
        var folder = await NewFolderAsync();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager);

        var response = await SetGrants(folder, new GrantDto(user.Id, FolderAccessLevel.Read), new GrantDto(user.Id, FolderAccessLevel.Write));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerTheory]
    [InlineData("""{}""")]
    [InlineData("""{"grants":null}""")]
    [InlineData("""{"grants":[{"userId":"00000000-0000-0000-0000-000000000000","access":"Read"}]}""")]
    [InlineData("""{"grants":[{"userId":"11111111-1111-1111-1111-111111111111","access":"Owner"}]}""")]
    [InlineData("""{"grants":[{"userId":"11111111-1111-1111-1111-111111111111","access":1}]}""")]
    [InlineData("""{"grants":[{"userId":"11111111-1111-1111-1111-111111111111","access":"Read, Write"}]}""")]
    public async Task A_malformed_permission_request_is_a_400_and_a_missing_list_never_means_remove_everyone(string json)
    {
        var response = await Client.SendAsync(HttpMethod.Put, $"/api/folders/{_world.CircularsId}/permissions", json, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var entries = await ApiClient.ReadAsync<List<FolderGrantEntry>>(await Client.GetAsync($"/api/folders/{_world.CircularsId}/permissions", _world.Admin.Token));
        entries.Count.ShouldBe(2); // the seeded grants are intact
    }

    [SqlServerFact]
    public async Task A_permission_change_and_its_audit_row_are_written_together()
    {
        var folder = await NewFolderAsync();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager);

        await SetGrants(folder, new GrantDto(user.Id, FolderAccessLevel.Write));

        var audit = await ApiClient.ReadAsync<PagedResultOf<Application.Audit.AuditLogItem>>(
            await Client.GetAsync("/api/admin/audit?action=folder.permissions_changed&pageSize=200", _world.Admin.Token));
        var row = audit.Items.Single(r => r.ResourceId == folder.ToString());
        row.Details.ShouldNotBeNull().ShouldContain("added=1");
        row.Details.ShouldContain(user.Id.ToString());
        row.Details.ShouldNotContain("@");
        row.UserId.ShouldBe(_world.Admin.User.Id);
    }
}
