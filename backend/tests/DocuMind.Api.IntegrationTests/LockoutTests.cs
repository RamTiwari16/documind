using DocuMind.Api.Identity;
using DocuMind.Application.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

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

    private async Task<(int FailedCount, bool Locked)> StateOfAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking()
            .Where(u => u.Id == userId).Select(u => new { u.AccessFailedCount, u.LockoutEnd }).SingleAsync();
        return (row.AccessFailedCount, row.LockoutEnd is { } end && end >= DateTimeOffset.UtcNow);
    }

    [SqlServerFact]
    public async Task An_aborted_login_with_the_correct_password_never_leaves_the_owner_refused()
    {
        // Angular cancels in-flight requests and mobile networks drop them. After four typos, aborting a correct login at any
        // moment must leave the owner able to sign in (the version that reserved a slot first stranded it and locked the account).
        var (client, _, email, password, _) = await NewUserAsync();
        var random = new Random(7);

        for (var trial = 0; trial < 25; trial++)
        {
            for (var i = 0; i < 4; i++)
            {
                await client.LoginAsync(email, $"Wrong-Passw0rd-{trial}-{i}");
            }

            using var abort = new CancellationTokenSource();
            abort.CancelAfter(random.Next(1, 150));
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new LoginRequest(email, password), options: ApiClient.Json),
            };
            try
            {
                using var _ = await client.Http.SendAsync(request, abort.Token);
            }
            catch (OperationCanceledException)
            {
                // aborted by the client, as intended
            }

            await Task.Delay(250); // let whatever the server was doing finish
            (await client.LoginAsync(email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK, $"trial {trial}");
        }
    }

    [SqlServerFact]
    public async Task An_aborted_wrong_guess_leaves_a_consistent_state_never_five_failures_without_a_lock()
    {
        var (client, adminToken, _, _, _) = await NewUserAsync();
        var random = new Random(11);

        for (var trial = 0; trial < 20; trial++)
        {
            var password = TestSecrets.Password();
            var user = await client.CreateUserAsync(adminToken, Role.Viewer, password);
            for (var i = 0; i < 4; i++)
            {
                await client.LoginAsync(user.Email, $"Wrong-Passw0rd-{i}");
            }

            using var abort = new CancellationTokenSource();
            abort.CancelAfter(random.Next(1, 150));
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new LoginRequest(user.Email, "Wrong-Passw0rd-aborted"), options: ApiClient.Json),
            };
            try
            {
                using var _ = await client.Http.SendAsync(request, abort.Token);
            }
            catch (OperationCanceledException)
            {
            }

            await Task.Delay(250);
            var (failed, locked) = await StateOfAsync(user.Id);

            // Either the guess was never evaluated (4 failures, open) or it was counted and tipped the lock (0, locked).
            // 5 failures without a lock is the stranded state that refused the owner.
            (locked ? failed == 0 : failed == 4).ShouldBeTrue($"trial {trial}: failed={failed} locked={locked}");
        }
    }

    [SqlServerFact]
    public async Task A_user_whose_lock_out_is_switched_off_is_never_locked_and_never_refused_as_locked()
    {
        var (client, _, email, password, userId) = await NewUserAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<DocuMind.Infrastructure.Identity.ApplicationUser>>();
            (await users.SetLockoutEnabledAsync((await users.FindByIdAsync(userId.ToString()))!, false)).Succeeded.ShouldBeTrue();
        }

        for (var i = 0; i < 8; i++)
        {
            (await client.LoginAsync(email, $"Wrong-Passw0rd-{i}")).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await client.LoginAsync(email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task A_locked_account_is_refused_at_once_even_while_another_attempt_holds_its_turn()
    {
        // Refused attempts must not queue behind each other: a flood against a locked account would otherwise delay every
        // other attempt on it (up to the wait limit) without ever being able to succeed.
        var (client, _, email, password, userId) = await NewUserAsync();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt);
        }

        var gate = factory.Services.GetRequiredService<DocuMind.Infrastructure.Identity.LoginAttemptGate>();
        using var held = await gate.EnterAsync(userId, TimeSpan.FromSeconds(1), CancellationToken.None);
        held.ShouldNotBeNull();

        var attempt1 = client.LoginAsync(email, password);
        var finished = await Task.WhenAny(attempt1, Task.Delay(TimeSpan.FromSeconds(5)));

        finished.ShouldBe(attempt1, "a locked account must be refused without waiting for the turn");
        (await attempt1).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Waits until a login attempt has passed the pre-check and the hash and is queued for the account's turn.</summary>
    private static async Task WaitUntilQueuedAsync(DocuMind.Infrastructure.Identity.LoginAttemptGate gate, Guid userId, Task<LoginResult> login)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (gate.Interested(userId) < 2)
        {
            login.IsCompleted.ShouldBeFalse("the login finished instead of waiting for its turn");
            (DateTime.UtcNow < deadline).ShouldBeTrue("the login never reached the queue");
            await Task.Delay(10);
        }
    }

    [SqlServerFact]
    public async Task An_attempt_on_an_open_account_acts_on_its_result_only_when_it_has_its_turn()
    {
        var (client, _, email, password, userId) = await NewUserAsync();
        var gate = factory.Services.GetRequiredService<DocuMind.Infrastructure.Identity.LoginAttemptGate>();
        var held = await gate.EnterAsync(userId, TimeSpan.FromSeconds(1), CancellationToken.None);
        held.ShouldNotBeNull();

        var login = client.LoginAsync(email, password);
        await WaitUntilQueuedAsync(gate, userId, login); // hashed and waiting: it may not act until it has the turn

        login.IsCompleted.ShouldBeFalse();
        held.Dispose();
        (await login).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task A_correct_password_that_arrives_after_the_lock_was_set_is_discarded_and_changes_nothing()
    {
        // The core of the lock-out: the attempt checked the password while the account was open, but by the time it has its turn
        // the lock exists. Its result must be thrown away (no sign-in, no counter reset), even though the password was right.
        var (client, _, email, password, userId) = await NewUserAsync();
        for (var i = 0; i < 2; i++)
        {
            await client.LoginAsync(email, $"Wrong-Passw0rd-{i}");
        }

        var gate = factory.Services.GetRequiredService<DocuMind.Infrastructure.Identity.LoginAttemptGate>();
        var held = await gate.EnterAsync(userId, TimeSpan.FromSeconds(1), CancellationToken.None);
        held.ShouldNotBeNull();
        var login = client.LoginAsync(email, password);
        await WaitUntilQueuedAsync(gate, userId, login);

        using (var scope = factory.Services.CreateScope())
        {
            var end = DateTimeOffset.UtcNow.AddMinutes(15);
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, end)); // another request tipped the account into lock-out
        }

        held.Dispose();
        var result = await login;

        result.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        result.RefreshCookie.ShouldBeNull();
        var (failed, locked) = await StateOfAsync(userId);
        failed.ShouldBe(2); // not reset by the discarded success
        locked.ShouldBeTrue();
    }

    [SqlServerFact]
    public async Task A_stale_write_by_another_part_of_the_system_can_no_longer_erase_a_lock()
    {
        // UserManager writes the whole user row back. The login's counter and lock updates are single statements that used to
        // leave the row's concurrency stamp alone, so a stale copy (a role change that loaded the user a moment earlier)
        // silently erased a lock set in between. They replace the stamp now, so the stale write fails with a concurrency error.
        var (client, _, email, _, userId) = await NewUserAsync();
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<DocuMind.Infrastructure.Identity.ApplicationUser>>();
        var stale = await users.FindByIdAsync(userId.ToString());
        stale.ShouldNotBeNull();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await client.LoginAsync(email, "Wrong-Passw0rd-" + attempt); // locks the account behind the stale copy's back
        }

        var result = await users.UpdateSecurityStampAsync(stale);

        result.Succeeded.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.Code == "ConcurrencyFailure");
        (await StateOfAsync(userId)).Locked.ShouldBeTrue();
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
