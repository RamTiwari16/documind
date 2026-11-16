using DocuMind.Api.Folders;
using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Test-only controller whose actions sit behind the REAL CanReadFolder / CanWriteFolder policies, standing in for the upload and
/// download endpoints of M2. It also has an action that throws, to prove 500 bodies leak nothing.
/// </summary>
[Route("test")]
public sealed class PolicyProbeController : ApiControllerBase
{
    public const string SecretExceptionText = "super-secret-connection-detail";

    [HttpGet("folders/{id:guid}/read")]
    [RequireFolderAccess(Policies.CanReadFolder)]
    public IActionResult Read(Guid id) => Ok("read");

    [HttpGet("folders/{id:guid}/write")]
    [RequireFolderAccess(Policies.CanWriteFolder)]
    public IActionResult Write(Guid id) => Ok("write");

    [HttpGet("boom")]
    public IActionResult Boom() => Ok(Explode());

    [HttpGet("open")]
    [AllowAnonymous]
    public IActionResult Open() => Ok("open");

    private static string Explode() => throw new InvalidOperationException(SecretExceptionText);
}

public sealed class PolicyApiFactory : ApiFactory
{
    public PolicyApiFactory() => AddProbeController<PolicyProbeController>();
}

/// <summary>Acceptance criterion A8: the resource-based handler gives 404 / 403 / 200 exactly as ADR-003 says.</summary>
public class FolderPolicyTests(PolicyApiFactory factory) : IClassFixture<PolicyApiFactory>, IAsyncLifetime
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

    private async Task<HttpStatusCode> Call(string caller, Guid folder, string action) =>
        (await Client.GetAsync($"/test/folders/{folder}/{action}", caller.Length == 0 ? null : _world.TokenFor(caller))).StatusCode;

    [SqlServerTheory]
    [InlineData("admin", "read", HttpStatusCode.OK)]
    [InlineData("admin", "write", HttpStatusCode.OK)]
    [InlineData("manager", "read", HttpStatusCode.OK)]
    [InlineData("manager", "write", HttpStatusCode.OK)]
    [InlineData("viewer", "read", HttpStatusCode.OK)]
    [InlineData("viewer", "write", HttpStatusCode.Forbidden)] // can read, may not write: 403
    [InlineData("anonymous", "read", HttpStatusCode.Unauthorized)]
    [InlineData("anonymous", "write", HttpStatusCode.Unauthorized)]
    public async Task On_Public_Circulars_each_role_gets_the_status_the_policy_defines(string caller, string action, HttpStatusCode expected)
    {
        (await Call(caller == "anonymous" ? string.Empty : caller, _world.CircularsId, action)).ShouldBe(expected);
    }

    [SqlServerTheory]
    [InlineData("admin", "read", HttpStatusCode.OK)]
    [InlineData("admin", "write", HttpStatusCode.OK)]
    [InlineData("manager", "read", HttpStatusCode.OK)] // read-only grant
    [InlineData("manager", "write", HttpStatusCode.Forbidden)]
    [InlineData("viewer", "read", HttpStatusCode.NotFound)] // no grant: not even its existence is admitted
    [InlineData("viewer", "write", HttpStatusCode.NotFound)]
    public async Task On_Internal_Policies_each_role_gets_the_status_the_policy_defines(string caller, string action, HttpStatusCode expected)
    {
        (await Call(caller, _world.PoliciesId, action)).ShouldBe(expected);
    }

    [SqlServerTheory]
    [InlineData("admin")]
    [InlineData("manager")]
    [InlineData("viewer")]
    public async Task An_unknown_folder_is_a_404_for_everyone_who_is_signed_in(string caller)
    {
        (await Call(caller, Guid.NewGuid(), "read")).ShouldBe(HttpStatusCode.NotFound);
        (await Call(caller, Guid.NewGuid(), "write")).ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerFact]
    public async Task Write_denied_on_a_hidden_folder_looks_the_same_as_on_a_missing_one()
    {
        var hidden = await Client.GetAsync($"/test/folders/{_world.PoliciesId}/write", _world.Viewer.Token);
        var missing = await Client.GetAsync($"/test/folders/{Guid.NewGuid()}/write", _world.Viewer.Token);

        hidden.StatusCode.ShouldBe(missing.StatusCode);
        var hiddenBody = await ApiClient.ReadJsonAsync(hidden);
        var missingBody = await ApiClient.ReadJsonAsync(missing);
        foreach (var field in new[] { "status", "title", "detail", "code" })
        {
            hiddenBody.GetProperty(field).ToString().ShouldBe(missingBody.GetProperty(field).ToString(), field);
        }
    }

    [SqlServerFact]
    public async Task A_manager_demoted_to_viewer_keeps_a_leftover_write_grant_but_can_no_longer_write()
    {
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager, password);
        var folder = (await ApiClient.ReadAsync<Application.Folders.FolderSummary>(
            await Client.PostAsync("/api/folders", new CreateFolderRequest($"Leftover {Guid.NewGuid():N}", null), _world.Admin.Token))).Id;
        await Client.PutAsync($"/api/folders/{folder}/permissions", new SetPermissionsRequest([new GrantDto(user.Id, FolderAccessLevel.Write)]), _world.Admin.Token);
        var asManager = await Client.TokenForAsync(user.Email, password);
        (await Client.GetAsync($"/test/folders/{folder}/write", asManager)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = "Viewer" }, _world.Admin.Token);
        var asViewer = await Client.TokenForAsync(user.Email, password);

        (await Client.GetAsync($"/test/folders/{folder}/read", asViewer)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Client.GetAsync($"/test/folders/{folder}/write", asViewer)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [SqlServerFact]
    public async Task Access_follows_grant_changes_immediately_without_a_new_login()
    {
        var folder = (await ApiClient.ReadAsync<Application.Folders.FolderSummary>(
            await Client.PostAsync("/api/folders", new CreateFolderRequest($"Live {Guid.NewGuid():N}", null), _world.Admin.Token))).Id;
        var managerId = _world.Manager.User.Id;
        (await Client.GetAsync($"/test/folders/{folder}/read", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await Client.PutAsync($"/api/folders/{folder}/permissions", new SetPermissionsRequest([new GrantDto(managerId, FolderAccessLevel.Read)]), _world.Admin.Token);
        (await Client.GetAsync($"/test/folders/{folder}/read", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Client.GetAsync($"/test/folders/{folder}/write", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await Client.PutAsync($"/api/folders/{folder}/permissions", new SetPermissionsRequest([new GrantDto(managerId, FolderAccessLevel.Write)]), _world.Admin.Token);
        (await Client.GetAsync($"/test/folders/{folder}/write", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Client.PutAsync($"/api/folders/{folder}/permissions", new SetPermissionsRequest([]), _world.Admin.Token);
        (await Client.GetAsync($"/test/folders/{folder}/read", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerFact]
    public async Task An_endpoint_without_any_policy_is_closed_to_anonymous_callers_by_default_unless_it_opts_out()
    {
        (await Client.GetAsync("/test/open")).StatusCode.ShouldBe(HttpStatusCode.OK); // explicitly AllowAnonymous
        (await Client.GetAsync("/test/boom")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // no policy declared: denied
    }

    [SqlServerFact]
    public async Task An_unexpected_exception_is_a_500_problem_details_that_leaks_nothing()
    {
        var response = await Client.GetAsync("/test/boom", _world.Viewer.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var body = await response.Content.ReadAsStringAsync();
        body.ShouldNotContain(PolicyProbeController.SecretExceptionText);
        body.ShouldNotContain("InvalidOperationException");
        body.ShouldNotContain("at DocuMind", Case.Insensitive);
        body.ShouldNotContain("stack", Case.Insensitive);
    }
}
