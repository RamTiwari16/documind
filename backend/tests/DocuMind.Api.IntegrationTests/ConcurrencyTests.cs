using DocuMind.Api.Folders;
using DocuMind.Api.Identity;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Requests that race. Each of these returned 500 (or let guesses through) before the fixes, and none of them was covered:
/// two clicks, two admins, a logout racing a refresh. The unique indexes and concurrency checks always protected the data;
/// what matters here is that the CALLER gets a clean answer (409 = try again) and no security rule bends.
/// </summary>
public class ConcurrencyTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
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

    private static async Task<HttpStatusCode[]> StatusesOf(IEnumerable<Task<HttpResponseMessage>> calls) =>
        (await Task.WhenAll(calls)).Select(r => r.StatusCode).ToArray();

    // --- login ----------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Parallel_wrong_logins_never_500_evaluate_at_most_five_guesses_lock_the_account_and_audit_every_attempt()
    {
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);
        const int attempts = 30;

        var results = await Task.WhenAll(Enumerable.Range(0, attempts).Select(i => Client.LoginAsync(user.Email, $"Wrong-Passw0rd-{i}")));

        results.ShouldAllBe(r => r.Response.StatusCode == HttpStatusCode.Unauthorized); // before: 24 of 30 were 500
        (await Client.LoginAsync(user.Email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // locked

        var rows = (await ApiClient.ReadAsync<PagedResultOf<Application.Audit.AuditLogItem>>(
            await Client.GetAsync($"/api/admin/audit?userId={user.Id}&action=auth.&pageSize=200", _world.Admin.Token))).Items;
        rows.Count(r => r.Action == "auth.login_failed").ShouldBe(attempts + 1); // before: most were lost to the 500s
        rows.Count(r => r.Action == "auth.account_locked").ShouldBe(1);
        // Exactly five guesses got an answer: four plain failures and the fifth, which is reported as the lock-out it started.
        // Every other attempt (and the final correct one) was refused as locked, whatever its password hash said.
        int Reasoned(string reason) =>
            rows.Count(r => r.Action == "auth.login_failed" && r.Details!.Contains($"reason={reason}", StringComparison.Ordinal));
        Reasoned("bad_credentials").ShouldBe(4);
        Reasoned("locked_out").ShouldBe(attempts + 1 - 4);
        Reasoned("too_many_queued_attempts").ShouldBe(0);
    }

    [SqlServerFact]
    public async Task A_correct_password_among_parallel_wrong_ones_never_returns_500()
    {
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);

        var calls = Enumerable.Range(0, 12).Select(i => Client.LoginAsync(user.Email, i == 6 ? password : $"Wrong-Passw0rd-{i}")).ToArray();
        var results = await Task.WhenAll(calls);

        results.ShouldAllBe(r => r.Response.StatusCode == HttpStatusCode.OK || r.Response.StatusCode == HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task Parallel_correct_logins_all_succeed_and_the_owner_is_never_locked()
    {
        // Before the final design a burst of 6+ concurrent correct logins refused most of them and locked the real owner.
        var password = TestSecrets.Password();
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Client.LoginAsync(user.Email, password)));

        results.ShouldAllBe(r => r.Response.StatusCode == HttpStatusCode.OK);
        (await Client.LoginAsync(user.Email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK); // not locked afterwards
    }

    [SqlServerFact]
    public async Task Overlapping_correct_logins_after_four_typos_all_succeed_and_reset_the_counter()
    {
        // The reviewer's exact scenario: four failures, then two parallel logins with the CORRECT password (a double click).
        // Sequentially both succeed and the counter resets; the same must hold in parallel (it used to lock the account).
        for (var round = 0; round < 3; round++)
        {
            var password = TestSecrets.Password();
            var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);
            for (var i = 0; i < 4; i++)
            {
                await Client.LoginAsync(user.Email, $"Wrong-Passw0rd-{i}");
            }

            var both = await Task.WhenAll(Client.LoginAsync(user.Email, password), Client.LoginAsync(user.Email, password));

            both.ShouldAllBe(r => r.Response.StatusCode == HttpStatusCode.OK, $"round {round}");
            // Counter was reset by the success: four more typos still do not lock, and the correct password still works.
            for (var i = 0; i < 4; i++)
            {
                await Client.LoginAsync(user.Email, $"Wrong-Passw0rd-again-{i}");
            }

            (await Client.LoginAsync(user.Email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK, $"round {round}");
        }
    }

    // --- check-then-insert races -----------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Creating_the_same_folder_in_parallel_gives_one_201_and_409s_never_a_500()
    {
        var name = $"Race {Guid.NewGuid():N}";

        var statuses = await StatusesOf(Enumerable.Range(0, 8).Select(_ =>
            Client.PostAsync("/api/folders", new CreateFolderRequest(name, null), _world.Admin.Token)));

        statuses.Count(s => s == HttpStatusCode.Created).ShouldBe(1);
        statuses.ShouldAllBe(s => s == HttpStatusCode.Created || s == HttpStatusCode.Conflict);
    }

    [SqlServerFact]
    public async Task Creating_the_same_user_in_parallel_gives_one_201_and_409s_never_a_500()
    {
        var email = $"race-{Guid.NewGuid():N}@documind.test";

        var statuses = await StatusesOf(Enumerable.Range(0, 6).Select(_ =>
            Client.PostAsync("/api/admin/users", new CreateUserRequest(email, "Race", TestSecrets.Password(), Role.Viewer, "QA", "en"), _world.Admin.Token)));

        statuses.Count(s => s == HttpStatusCode.Created).ShouldBe(1);
        statuses.ShouldAllBe(s => s == HttpStatusCode.Created || s == HttpStatusCode.Conflict);
    }

    [SqlServerFact]
    public async Task Setting_the_same_folders_permissions_in_parallel_never_500s_and_ends_consistent()
    {
        var folder = (await ApiClient.ReadAsync<Application.Folders.FolderSummary>(
            await Client.PostAsync("/api/folders", new CreateFolderRequest($"Grants {Guid.NewGuid():N}", null), _world.Admin.Token))).Id;
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager);
        var body = new SetPermissionsRequest([new GrantDto(user.Id, Domain.Folders.FolderAccessLevel.Read)]);

        var statuses = await StatusesOf(Enumerable.Range(0, 6).Select(_ =>
            Client.PutAsync($"/api/folders/{folder}/permissions", body, _world.Admin.Token)));

        statuses.ShouldAllBe(s => s == HttpStatusCode.NoContent || s == HttpStatusCode.Conflict);
        statuses.ShouldContain(HttpStatusCode.NoContent);
        var entries = await ApiClient.ReadAsync<List<Application.Folders.FolderGrantEntry>>(await Client.GetAsync($"/api/folders/{folder}/permissions", _world.Admin.Token));
        entries.Count.ShouldBe(1);
    }

    // --- the last-admin rule --------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Two_admins_demoting_each_other_at_once_never_500_and_one_admin_always_remains()
    {
        var password = TestSecrets.Password();
        var second = await Client.CreateUserAsync(_world.Admin.Token, Role.Admin, password);
        var secondToken = await Client.TokenForAsync(second.Email, password);

        var statuses = await StatusesOf(
        [
            Client.PutAsync($"/api/admin/users/{second.Id}/role", new { role = "Viewer" }, _world.Admin.Token),
            Client.PutAsync($"/api/admin/users/{_world.Admin.User.Id}/role", new { role = "Viewer" }, secondToken),
        ]);

        // One may win (204); the other is refused as the last admin (409), lost the deadlock (409) or arrives after its own
        // token was ended by the winner's demotion (401). Never a server error.
        statuses.ShouldAllBe(s => s == HttpStatusCode.NoContent || s == HttpStatusCode.Conflict || s == HttpStatusCode.Unauthorized);

        var firstAdminStillAdmin = await IsAdminAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var secondAdminStillAdmin = await IsAdminAsync(second.Email, password);
        (firstAdminStillAdmin || secondAdminStillAdmin).ShouldBeTrue("the system must never be left without an administrator");

        // Put the world back for the next test in this class (each test reloads the seeded users, and the race may have demoted
        // the seeded admin): promote the seeded admin again through whichever admin survived, then retire the second one.
        if (!firstAdminStillAdmin)
        {
            var survivor = await Client.TokenForAsync(second.Email, password);
            (await Client.PutAsync($"/api/admin/users/{_world.Admin.User.Id}/role", new { role = "Admin" }, survivor)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var restored = await Client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        (await Client.PutAsync($"/api/admin/users/{second.Id}/role", new { role = "Viewer" }, restored)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    private async Task<bool> IsAdminAsync(string email, string password)
    {
        var login = await Client.LoginAsync(email, password);
        return login.Response.IsSuccessStatusCode &&
               (await Client.GetAsync("/api/admin/users", login.AccessToken)).StatusCode == HttpStatusCode.OK;
    }

    // --- refresh and logout racing --------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Parallel_refreshes_answer_only_200_401_or_409_and_a_409_never_clears_the_cookie()
    {
        for (var round = 0; round < 5; round++)
        {
            var login = await Client.LoginAsync(ApiFactory.ManagerEmail, factory.ManagerPassword);

            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Client.RefreshAsync(login.RefreshCookie)));

            results.ShouldAllBe(r => r.Response.StatusCode == HttpStatusCode.OK ||
                                     r.Response.StatusCode == HttpStatusCode.Unauthorized ||
                                     r.Response.StatusCode == HttpStatusCode.Conflict);
            foreach (var lost in results.Where(r => r.Response.StatusCode == HttpStatusCode.Conflict))
            {
                // The winner's response carries the live cookie; the loser must not overwrite it with a deletion.
                ApiClient.SetCookieHeader(lost.Response).ShouldBeNull();
            }
        }
    }

    [SqlServerFact]
    public async Task A_logout_that_races_a_refresh_always_succeeds_and_leaves_no_live_session()
    {
        for (var round = 0; round < 10; round++)
        {
            var login = await Client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

            var logout = Client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { }, null, login.RefreshCookie);
            var refresh = Client.RefreshAsync(login.RefreshCookie);
            await Task.WhenAll(logout, refresh);

            (await logout).StatusCode.ShouldBe(HttpStatusCode.NoContent, $"round {round}"); // before: 500 in ~1 of 6 runs
            var survivor = (await refresh).RefreshCookie;
            if (survivor is not null)
            {
                // The refresh won the race and minted a new token. The logout must have ended THAT token too.
                (await Client.RefreshAsync(survivor)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"round {round}");
            }
        }
    }
}
