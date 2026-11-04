using DocuMind.Application.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criterion A1 (lock-out) and the lock-out audit event.</summary>
public class LockoutTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(ApiClient Client, string AdminToken, string Email, string Password, Guid UserId)> NewUserAsync()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var password = TestSecrets.Password();
        var user = await client.CreateUserAsync(admin, Role.Viewer, password);
        return (client, admin, user.Email, password, user.Id);
    }

    [SqlServerFact]
    public async Task Five_wrong_passwords_lock_the_account_and_then_even_the_correct_password_fails()
    {
        var (client, _, email, password, _) = await NewUserAsync();

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            (await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var correct = await client.LoginAsync(email, password);

        correct.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        correct.RefreshCookie.ShouldBeNull();
    }

    [SqlServerFact]
    public async Task Four_wrong_passwords_do_not_lock_the_account()
    {
        var (client, _, email, password, _) = await NewUserAsync();

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
        }

        (await client.LoginAsync(email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task A_successful_login_resets_the_failure_counter()
    {
        var (client, _, email, password, _) = await NewUserAsync();

        for (var round = 0; round < 3; round++)
        {
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
            }

            (await client.LoginAsync(email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK, $"round {round}");
        }
    }

    [SqlServerFact]
    public async Task A_locked_account_answers_exactly_like_a_wrong_password()
    {
        var (client, _, email, password, _) = await NewUserAsync();
        var beforeLock = await ApiClient.ReadJsonAsync((await client.LoginAsync(email, "Wrong-Passw0rd-0")).Response);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
        }

        var whileLocked = await ApiClient.ReadJsonAsync((await client.LoginAsync(email, password)).Response);

        whileLocked.GetProperty("code").GetString().ShouldBe(beforeLock.GetProperty("code").GetString());
        whileLocked.GetProperty("detail").GetString().ShouldBe(beforeLock.GetProperty("detail").GetString());
        whileLocked.GetProperty("title").GetString().ShouldBe(beforeLock.GetProperty("title").GetString());
    }

    [SqlServerFact]
    public async Task Failures_for_one_account_never_lock_another()
    {
        var (client, _, email, _, _) = await NewUserAsync();
        var (_, _, otherEmail, otherPassword, _) = await NewUserAsync();
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
        }

        (await client.LoginAsync(otherEmail, otherPassword)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task A_locked_out_user_keeps_their_session_the_access_token_and_a_live_refresh_cookie()
    {
        // Lock-out stops password guessing. It must not become a way to end somebody else's session: anyone who knows an email
        // could otherwise keep that user (the only Admin, say) signed out by failing logins every fifteen minutes.
        var (client, _, email, password, _) = await NewUserAsync();
        var session = await client.LoginAsync(email, password);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
        }

        var refreshed = await client.RefreshAsync(session.RefreshCookie);

        refreshed.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        refreshed.RefreshCookie.ShouldNotBeNull().ShouldNotBe(session.RefreshCookie); // a new live cookie, not a deletion
        (await client.GetAsync("/api/me", session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/api/me", refreshed.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        // ...while a new password login is still refused.
        (await client.LoginAsync(email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task The_lockout_is_audited_once_when_it_starts()
    {
        var (client, adminToken, email, _, userId) = await NewUserAsync();
        for (var attempt = 1; attempt <= 7; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
        }

        var response = await client.GetAsync($"/api/admin/audit?userId={userId}&action=auth.&pageSize=100", adminToken);
        var rows = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(response)).Items;

        rows.Count(r => r.Action == "auth.account_locked").ShouldBe(1);
        rows.Count(r => r.Action == "auth.login_failed").ShouldBe(7);
    }

    [SqlServerFact]
    public async Task Unknown_emails_are_never_locked_and_never_reveal_themselves()
    {
        var client = factory.NewClient();
        var email = $"ghost-{Guid.NewGuid():N}@documind.test";

        for (var attempt = 1; attempt <= 8; attempt++)
        {
            var response = await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
            response.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }
}

/// <summary>Test-side shape of the paged JSON (the server type is generic over Application records).</summary>
public sealed record PagedResultOf<T>(List<T> Items, int Page, int PageSize, int TotalCount);
