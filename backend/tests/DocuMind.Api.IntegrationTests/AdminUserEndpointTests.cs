using System.Net.Http.Json;
using DocuMind.Api.Identity;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criterion A5 (behaviour; the 401/403/200 matrix is in AccessMatrixTests).</summary>
public class AdminUserEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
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

    private static CreateUserRequest Valid(string? email = null, string? password = null, string? language = "en") =>
        new(email ?? $"new-{Guid.NewGuid():N}@documind.test", "New User", password ?? TestSecrets.Password(), Role.Manager, "Legal", language);

    // --- list ---------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task The_user_list_contains_the_seeded_users_and_never_exposes_secrets()
    {
        var response = await Client.GetAsync("/api/admin/users?pageSize=100", _world.Admin.Token);

        var text = await response.Content.ReadAsStringAsync();
        text.ShouldContain(ApiFactory.AdminEmail);
        text.ShouldContain(ApiFactory.ViewerEmail);
        text.ShouldNotContain("stamp", Case.Insensitive);
        text.ShouldNotContain("passwordHash", Case.Insensitive);
        text.ShouldNotContain("lockout", Case.Insensitive);
    }

    [SqlServerFact]
    public async Task The_user_list_is_paged_and_ordered_by_email()
    {
        for (var i = 0; i < 3; i++)
        {
            (await Client.PostAsync("/api/admin/users", Valid(), _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var firstPage = await ApiClient.ReadAsync<PagedResultOf<UserProfile>>(await Client.GetAsync("/api/admin/users?page=1&pageSize=2", _world.Admin.Token));
        var secondPage = await ApiClient.ReadAsync<PagedResultOf<UserProfile>>(await Client.GetAsync("/api/admin/users?page=2&pageSize=2", _world.Admin.Token));

        firstPage.Items.Count.ShouldBe(2);
        firstPage.TotalCount.ShouldBeGreaterThanOrEqualTo(6);
        secondPage.Items.Select(u => u.Id).ShouldNotContain(firstPage.Items[0].Id);
        firstPage.Items.Select(u => u.Email).ShouldBe(firstPage.Items.Select(u => u.Email).OrderBy(e => e, StringComparer.OrdinalIgnoreCase));
    }

    [SqlServerTheory]
    [InlineData("page=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=201")]
    [InlineData("page=abc")]
    public async Task Bad_paging_values_are_a_400(string query)
    {
        var response = await Client.GetAsync($"/api/admin/users?{query}", _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // --- create -------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_created_user_can_log_in_with_the_given_password_and_has_the_given_role_and_profile()
    {
        var request = Valid(language: "hi");

        var response = await Client.PostAsync("/api/admin/users", request, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.Location!.ToString().ShouldStartWith("/api/admin/users/");
        var created = await ApiClient.ReadAsync<UserProfile>(response);
        created.Role.ShouldBe(Role.Manager);
        created.Department.ShouldBe("Legal");
        created.Language.ShouldBe("hi");

        var login = await Client.LoginAsync(request.Email!, request.Password!);
        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        login.Body!.User.Id.ShouldBe(created.Id);
    }

    [SqlServerFact]
    public async Task The_create_response_never_contains_the_password()
    {
        var request = Valid();

        var response = await Client.PostAsync("/api/admin/users", request, _world.Admin.Token);

        (await response.Content.ReadAsStringAsync()).ShouldNotContain(request.Password!);
    }

    [SqlServerTheory]
    [InlineData("admin@documind.local")]
    [InlineData("ADMIN@DOCUMIND.LOCAL")]
    public async Task A_duplicate_email_in_any_casing_is_a_409(string email)
    {
        var response = await Client.PostAsync("/api/admin/users", Valid(email), _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("User.EmailTaken");
    }

    [SqlServerTheory]
    [InlineData("short1A")]
    [InlineData("alllowercase1234567")]
    [InlineData("ALLUPPERCASE1234567")]
    [InlineData("NoDigitsInThisOne")]
    public async Task A_password_that_breaks_the_policy_is_a_400_with_a_password_error_and_is_not_echoed(string password)
    {
        var response = await Client.PostAsync("/api/admin/users", Valid(password: password), _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.ShouldContain("password", Case.Insensitive);
        body.ShouldNotContain(password);
    }

    [SqlServerTheory]
    [InlineData("""{"email":"x@documind.test","displayName":"X","password":"Aa1-valid-password","role":"Root","department":"","language":"en"}""")]
    [InlineData("""{"email":"x@documind.test","displayName":"X","password":"Aa1-valid-password","role":2,"department":"","language":"en"}""")]
    [InlineData("""{"email":"x@documind.test","displayName":"X","password":"Aa1-valid-password","role":"Viewer, Manager","department":"","language":"en"}""")]
    [InlineData("""{"email":"x@documind.test","displayName":"X","password":"Aa1-valid-password","department":"","language":"en"}""")]
    [InlineData("""{"email":"not-an-email","displayName":"X","password":"Aa1-valid-password","role":"Viewer","department":"","language":"en"}""")]
    [InlineData("""{"email":"x@documind.test","displayName":"","password":"Aa1-valid-password","role":"Viewer","department":"","language":"en"}""")]
    [InlineData("""{"email":"x@documind.test","displayName":"X","password":"Aa1-valid-password","role":"Viewer","department":"","language":"fr"}""")]
    [InlineData("""{}""")]
    public async Task An_invalid_create_request_is_a_400_and_creates_nothing(string json)
    {
        var before = (await ApiClient.ReadAsync<PagedResultOf<UserProfile>>(await Client.GetAsync("/api/admin/users?pageSize=200", _world.Admin.Token))).TotalCount;

        var response = await Client.SendAsync(HttpMethod.Post, "/api/admin/users", json, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var after = (await ApiClient.ReadAsync<PagedResultOf<UserProfile>>(await Client.GetAsync("/api/admin/users?pageSize=200", _world.Admin.Token))).TotalCount;
        after.ShouldBe(before);
    }

    [SqlServerFact]
    public async Task A_manager_cannot_create_an_admin_even_with_a_perfect_request()
    {
        var request = Valid() with { Role = Role.Admin };

        var response = await Client.PostAsync("/api/admin/users", request, _world.Manager.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Client.LoginAsync(request.Email!, request.Password!)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // --- change role ----------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Changing_a_role_works_and_is_visible_on_the_next_login()
    {
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);

        (await Client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = "manager" }, _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Client.LoginAsync(user.Email, password)).Body!.User.Role.ShouldBe(Role.Manager);
    }

    [SqlServerFact]
    public async Task Changing_the_role_of_an_unknown_user_is_a_404()
    {
        var response = await Client.PutAsync($"/api/admin/users/{Guid.NewGuid()}/role", new { role = "Viewer" }, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerTheory]
    [InlineData("""{"role":"Root"}""")]
    [InlineData("""{"role":3}""")]
    [InlineData("""{"role":"Viewer, Manager"}""")]
    [InlineData("""{"role":"Viewer,Manager"}""")]
    [InlineData("""{"role":" Viewer"}""")]
    [InlineData("""{"role":"1"}""")]
    [InlineData("""{"role":null}""")]
    [InlineData("""{}""")]
    public async Task An_invalid_role_is_a_400_and_changes_nothing(string json)
    {
        var response = await Client.SendAsync(HttpMethod.Put, $"/api/admin/users/{_world.Viewer.User.Id}/role", json, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Client.GetAsync("/api/me", _world.Viewer.Token)).StatusCode.ShouldBe(HttpStatusCode.OK); // still a Viewer, still signed in
    }

    [SqlServerFact]
    public async Task The_last_admin_cannot_be_demoted_not_even_by_themselves()
    {
        // The seeded admin is the only Admin in this database.
        var admins = (await ApiClient.ReadAsync<PagedResultOf<UserProfile>>(await Client.GetAsync("/api/admin/users?pageSize=200", _world.Admin.Token)))
            .Items.Count(u => u.Role == Role.Admin);
        admins.ShouldBe(1);

        var response = await Client.PutAsync($"/api/admin/users/{_world.Admin.User.Id}/role", new { role = "Viewer" }, _world.Admin.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("User.LastAdmin");
        (await Client.GetAsync("/api/admin/users", _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task An_admin_can_be_demoted_by_another_admin_and_then_loses_admin_access_at_once()
    {
        var password = TestSecrets.Password();
        var second = await Client.CreateUserAsync(_world.Admin.Token, Role.Admin, password);
        var secondToken = await Client.TokenForAsync(second.Email, password);

        // Two admins exist, so demoting the seeded one is allowed.
        (await Client.PutAsync($"/api/admin/users/{_world.Admin.User.Id}/role", new { role = "Manager" }, secondToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Client.GetAsync("/api/admin/users", _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // old token is dead

        // Put the world back for the other tests: restore the seeded admin, then retire the second one.
        (await Client.PutAsync($"/api/admin/users/{_world.Admin.User.Id}/role", new { role = "Admin" }, secondToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _world = await SeededWorld.LoadAsync(factory);
        (await Client.PutAsync($"/api/admin/users/{second.Id}/role", new { role = "Viewer" }, _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [SqlServerFact]
    public async Task A_users_role_change_is_audited_with_who_what_and_the_number_of_ended_sessions()
    {
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);
        await Client.LoginAsync(user.Email, password);
        await Client.LoginAsync(user.Email, password);

        await Client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = "Manager" }, _world.Admin.Token);

        var audit = await ApiClient.ReadAsync<PagedResultOf<Application.Audit.AuditLogItem>>(
            await Client.GetAsync("/api/admin/audit?action=user.role_changed&pageSize=100", _world.Admin.Token));
        var row = audit.Items.Single(r => r.ResourceId == user.Id.ToString());
        row.UserId.ShouldBe(_world.Admin.User.Id);
        row.Details.ShouldNotBeNull().ShouldContain("from=Viewer;to=Manager;sessions_revoked=2");
    }

    [SqlServerFact]
    public async Task Json_with_the_wrong_content_type_or_no_body_is_a_client_error_not_a_server_error()
    {
        var noBody = await Client.SendAsync(HttpMethod.Post, "/api/admin/users", null, _world.Admin.Token);
        var wrongType = new HttpRequestMessage(HttpMethod.Post, "/api/admin/users")
        {
            Content = new StringContent("a=b", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        wrongType.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _world.Admin.Token);
        var wrong = await Client.Http.SendAsync(wrongType);

        ((int)noBody.StatusCode).ShouldBeInRange(400, 499);
        ((int)wrong.StatusCode).ShouldBeInRange(400, 499);
        _ = await wrong.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
    }
}
