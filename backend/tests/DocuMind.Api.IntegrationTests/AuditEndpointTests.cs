using DocuMind.Api.Folders;
using DocuMind.Application.Audit;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criterion A9: every auth and permission event is audited, safely, and only an Admin can read it.</summary>
public class AuditEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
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

    private async Task<List<AuditLogItem>> AuditAsync(string query = "") =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await Client.GetAsync($"/api/admin/audit?pageSize=200{query}", _world.Admin.Token))).Items;

    [SqlServerFact]
    public async Task Every_security_relevant_event_leaves_an_audit_row()
    {
        var password = TestSecrets.Password();
        var created = await Client.CreateUserAsync(_world.Admin.Token, Role.Manager, password);                  // user.created
        await Client.LoginAsync(created.Email, "Wrong-Passw0rd-1");                                               // auth.login_failed
        var session = await Client.LoginAsync(created.Email, password);                                           // auth.login_succeeded
        var rotated = await Client.RefreshAsync(session.RefreshCookie);                                           // auth.token_refreshed
        await Client.RefreshAsync(session.RefreshCookie);                                                         // auth.token_reuse_detected
        var second = await Client.LoginAsync(created.Email, password);
        await Client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { }, null, second.RefreshCookie);        // auth.logout
        await Client.RefreshAsync(second.RefreshCookie);                                                          // auth.refresh_failed (revoked)
        for (var i = 0; i < 5; i++)
        {
            await Client.LoginAsync(created.Email, "Wrong-Passw0rd-x" + i);                                      // auth.account_locked
        }

        await Client.PutAsync($"/api/admin/users/{created.Id}/role", new { role = "Viewer" }, _world.Admin.Token); // user.role_changed
        var folder = await ApiClient.ReadAsync<Application.Folders.FolderSummary>(
            await Client.PostAsync("/api/folders", new CreateFolderRequest($"Audit {Guid.NewGuid():N}", null), _world.Admin.Token)); // folder.created
        await Client.PutAsync($"/api/folders/{folder.Id}/permissions", new SetPermissionsRequest([new GrantDto(created.Id, FolderAccessLevel.Read)]), _world.Admin.Token); // folder.permissions_changed

        var actions = (await AuditAsync()).Select(r => r.Action).ToHashSet();

        rotated.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        string[] expected =
        [
            "auth.login_succeeded", "auth.login_failed", "auth.account_locked", "auth.token_refreshed", "auth.refresh_failed",
            "auth.token_reuse_detected", "auth.logout", "user.created", "user.role_changed", "folder.created", "folder.permissions_changed",
        ];
        expected.Except(actions).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task Audit_rows_never_contain_a_password_a_token_a_refresh_cookie_or_a_clear_email()
    {
        var marker = Guid.NewGuid().ToString("N")[..10];
        var email = $"leakcheck.{marker}@documind.test";
        var password = TestSecrets.Password();
        var wrong = $"Wr0ng-{marker}-Passw0rd";
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password, email);
        await Client.LoginAsync(email, wrong);
        var session = await Client.LoginAsync(email, password);
        await Client.RefreshAsync(session.RefreshCookie);
        await Client.LoginAsync($"nobody.{marker}@documind.test", wrong);

        var text = System.Text.Json.JsonSerializer.Serialize(await AuditAsync(), ApiClient.Json);

        text.ShouldNotContain(password);
        text.ShouldNotContain(wrong);
        text.ShouldNotContain(session.RefreshCookie!);
        text.ShouldNotContain(session.AccessToken);
        text.ShouldNotContain($"leakcheck.{marker}");
        text.ShouldNotContain($"nobody.{marker}");
        text.ShouldContain("l***@documind.test"); // the masked form is what is kept
        _ = user;
    }

    [SqlServerFact]
    public async Task A_failed_login_row_names_the_user_when_known_and_not_when_unknown()
    {
        var password = TestSecrets.Password();
        var known = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer, password);
        await Client.LoginAsync(known.Email, "Wrong-Passw0rd-1");
        await Client.LoginAsync($"ghost-{Guid.NewGuid():N}@documind.test", "Wrong-Passw0rd-1");

        var failures = await AuditAsync("&action=auth.login_failed");

        failures.ShouldContain(r => r.UserId == known.Id && r.Outcome == AuditOutcome.Failure);
        failures.ShouldContain(r => r.UserId == null);
        failures.ShouldAllBe(r => r.Details!.Contains("reason=bad_credentials", StringComparison.Ordinal) || r.Details!.Contains("reason=locked_out", StringComparison.Ordinal));
    }

    [SqlServerFact]
    public async Task An_audit_row_carries_the_correlation_id_of_the_request_that_caused_it()
    {
        var correlation = $"test-{Guid.NewGuid():N}";
        var response = await Client.SendAsync(
            HttpMethod.Post, "/api/folders", new CreateFolderRequest($"Corr {Guid.NewGuid():N}", null), _world.Admin.Token,
            headers: new Dictionary<string, string> { ["X-Correlation-Id"] = correlation });
        var folder = await ApiClient.ReadAsync<Application.Folders.FolderSummary>(response);

        var row = (await AuditAsync("&action=folder.created")).Single(r => r.ResourceId == folder.Id.ToString());

        row.CorrelationId.ShouldBe(correlation);
        response.Headers.GetValues("X-Correlation-Id").Single().ShouldBe(correlation);
    }

    [SqlServerFact]
    public async Task Entries_are_listed_newest_first_and_can_be_filtered_by_user_action_and_time()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var user = await Client.CreateUserAsync(_world.Admin.Token, Role.Viewer);
        await Client.LoginAsync(user.Email, "Wrong-Passw0rd-1");
        var after = DateTimeOffset.UtcNow.AddSeconds(1);

        var all = await AuditAsync();
        var byUser = await AuditAsync($"&userId={user.Id}");
        var byAction = await AuditAsync("&action=user.");
        var byTime = await AuditAsync($"&from={Uri.EscapeDataString(before.ToString("O"))}&to={Uri.EscapeDataString(after.ToString("O"))}");

        all.Select(r => r.OccurredAt).ShouldBe(all.Select(r => r.OccurredAt).OrderByDescending(t => t));
        byUser.ShouldAllBe(r => r.UserId == user.Id);
        byAction.ShouldAllBe(r => r.Action.StartsWith("user.", StringComparison.Ordinal));
        byTime.ShouldAllBe(r => r.OccurredAt >= before && r.OccurredAt <= after);
        byTime.ShouldContain(r => r.Action == "user.created");
    }

    [SqlServerFact]
    public async Task The_audit_log_is_paged()
    {
        for (var i = 0; i < 3; i++)
        {
            await Client.LoginAsync($"nobody-{Guid.NewGuid():N}@documind.test", "Wrong-Passw0rd-1");
        }

        var first = await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(await Client.GetAsync("/api/admin/audit?page=1&pageSize=2", _world.Admin.Token));
        var second = await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(await Client.GetAsync("/api/admin/audit?page=2&pageSize=2", _world.Admin.Token));

        first.Items.Count.ShouldBe(2);
        first.TotalCount.ShouldBeGreaterThan(4);
        second.Items.Select(r => r.Id).ShouldNotContain(first.Items[0].Id);
    }

    [SqlServerFact]
    public async Task Entries_with_the_same_time_page_in_a_stable_order_on_SQL_Server()
    {
        // Newest first, then Id descending: both descending so the time index can be read backwards (a mixed order sorted the
        // whole table). Rows written by one request share a timestamp, so the tie-break decides which page they land on.
        var action = $"tie.{Guid.NewGuid():N}";
        var moment = DateTimeOffset.UtcNow.AddMinutes(-5);
        var rows = Enumerable.Range(0, 7)
            .Select(_ => DocuMind.Domain.Audit.AuditLog.Record(moment, null, action, AuditOutcome.Success, null, null, null, null))
            .ToList();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocuMind.Infrastructure.Persistence.AppDbContext>();
            db.AuditLogs.AddRange(rows);
            await db.SaveChangesAsync();
        }

        var seen = new List<Guid>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
                await Client.GetAsync($"/api/admin/audit?action={action}&page={page}&pageSize=3", _world.Admin.Token));
            seen.AddRange(result.Items.Select(r => r.Id));
        }

        // No gaps, no repeats, Id descending. SQL Server orders uniqueidentifier by its own byte rules (not .NET's Guid order),
        // so the expectation uses SqlGuid, which compares the way the database does.
        seen.ShouldBe(rows.Select(r => new System.Data.SqlTypes.SqlGuid(r.Id)).OrderByDescending(g => g).Select(g => g.Value).ToList());
    }

    [SqlServerTheory]
    [InlineData("page=0")]
    [InlineData("pageSize=500")]
    [InlineData("from=2026-01-02T00:00:00Z&to=2026-01-01T00:00:00Z")]
    [InlineData("userId=not-a-guid")]
    public async Task Bad_audit_filters_are_a_400(string query)
    {
        (await Client.GetAsync($"/api/admin/audit?{query}", _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerFact]
    public async Task A_viewer_and_a_manager_cannot_read_the_audit_log()
    {
        (await Client.GetAsync("/api/admin/audit", _world.Viewer.Token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Client.GetAsync("/api/admin/audit", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [SqlServerFact]
    public async Task Refreshing_with_a_token_nobody_issued_leaves_no_audit_row_so_anonymous_callers_cannot_grow_the_table()
    {
        var before = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(await Client.GetAsync("/api/admin/audit?pageSize=1", _world.Admin.Token))).TotalCount;

        for (var i = 0; i < 5; i++)
        {
            await Client.RefreshAsync(RefreshTokenSecretFor(i));
        }

        var after = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(await Client.GetAsync("/api/admin/audit?pageSize=1", _world.Admin.Token))).TotalCount;
        after.ShouldBe(before);
    }

    private static string RefreshTokenSecretFor(int i) => Domain.Identity.RefreshTokenSecret.NewRaw() + (i == int.MinValue ? "x" : string.Empty);

    [SqlServerFact]
    public async Task A_signed_in_callers_failed_login_for_someone_else_is_not_blamed_on_the_caller()
    {
        async Task<int> RowsAttributedToViewer() =>
            (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
                await Client.GetAsync($"/api/admin/audit?userId={_world.Viewer.User.Id}&action=auth.login_failed&pageSize=1", _world.Admin.Token))).TotalCount;
        var before = await RowsAttributedToViewer();

        // A signed-in Viewer posts a login for an email that does not exist.
        await Client.SendAsync(HttpMethod.Post, "/api/auth/login", new { email = $"ghost-{Guid.NewGuid():N}@documind.test", password = "Wrong-Passw0rd-1" }, _world.Viewer.Token);

        (await RowsAttributedToViewer()).ShouldBe(before);
    }

    [SqlServerFact]
    public async Task Text_typed_into_the_login_form_cannot_forge_fields_in_an_audit_row()
    {
        await Client.PostAsync("/api/auth/login", new { email = "x@evil.com;reason=locked_out;family_revoked=true", password = "Wrong-Passw0rd-1" });

        var failed = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await Client.GetAsync("/api/admin/audit?action=auth.login_failed&pageSize=20", _world.Admin.Token))).Items;

        failed.ShouldNotContain(r => r.Details!.Contains("family_revoked", StringComparison.Ordinal));
        failed.ShouldNotContain(r => r.Details!.Contains("evil.com", StringComparison.Ordinal));
        failed.ShouldContain(r => r.Details!.Contains("email=***", StringComparison.Ordinal));
    }
}
