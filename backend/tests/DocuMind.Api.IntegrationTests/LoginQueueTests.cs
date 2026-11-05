using DocuMind.Api.Identity;
using DocuMind.Application.Audit;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Only 300 ms of patience for a turn (the default is 10 s), so the "waited too long" branch can be exercised.</summary>
public sealed class ShortLoginQueueApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Auth:LoginQueueWait"] = "00:00:00.300",
    };
}

/// <summary>
/// The two places where an attempt's result is NOT acted on: it waited too long for its turn, or the account was locked
/// meanwhile. Both decide whether the five-guess limit holds under a flood, and neither was reachable by a test before the
/// wait became a setting (round-4 review: a mutation that let a timed-out attempt act anyway left every test green).
/// </summary>
public class LoginQueueTests(ShortLoginQueueApiFactory factory) : IClassFixture<ShortLoginQueueApiFactory>
{
    private async Task<(ApiClient Client, string AdminToken, UserProfile User, string Password)> NewUserAsync()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var password = TestSecrets.Password();
        var user = await client.CreateUserAsync(admin, Role.Viewer, password);
        return (client, admin, user, password);
    }

    [SqlServerFact]
    public async Task An_attempt_that_waits_too_long_for_its_turn_is_refused_without_acting_and_is_audited_as_such()
    {
        var (client, admin, user, password) = await NewUserAsync();
        for (var i = 0; i < 4; i++)
        {
            await client.LoginAsync(user.Email, $"Wrong-Passw0rd-{i}"); // one failure away from the lock
        }

        var gate = factory.Services.GetRequiredService<LoginAttemptGate>();
        var held = await gate.EnterAsync(user.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        held.ShouldNotBeNull();

        // The right password, but the turn never comes within 300 ms: refused, and the result of the hash is not used.
        var refused = await client.LoginAsync(user.Email, password);

        refused.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        refused.RefreshCookie.ShouldBeNull();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => new { u.AccessFailedCount, u.LockoutEnd }).SingleAsync();
            row.AccessFailedCount.ShouldBe(4); // neither reset by the (correct) result nor counted
            row.LockoutEnd.ShouldBeNull();
            (await db.RefreshTokens.CountAsync(t => t.UserId == user.Id)).ShouldBe(0); // nothing was issued
        }

        // The wrong password also waits and is refused WITHOUT being counted: a flood cannot lock the owner by queueing.
        (await client.LoginAsync(user.Email, "Wrong-Passw0rd-queued")).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using (var scope = factory.Services.CreateScope())
        {
            var failed = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking()
                .Where(u => u.Id == user.Id).Select(u => u.AccessFailedCount).SingleAsync();
            failed.ShouldBe(4);
        }

        var rows = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await client.GetAsync($"/api/admin/audit?userId={user.Id}&action=auth.&pageSize=100", admin))).Items;
        rows.Count(r => r.Action == "auth.login_failed" && r.Details!.Contains("reason=too_many_queued_attempts", StringComparison.Ordinal)).ShouldBe(2);
        rows.Count(r => r.Action == "auth.account_locked").ShouldBe(0);

        held.Dispose();
        (await client.LoginAsync(user.Email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK); // and the owner can still sign in
    }

    [Fact]
    public void The_queue_wait_must_be_a_sensible_length()
    {
        var validator = new AuthOptionsValidator();

        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromSeconds(10) }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromMilliseconds(100) }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromMilliseconds(99) }).Failed.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.Zero }).Failed.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromSeconds(61) }).Failed.ShouldBeTrue();
    }
}

/// <summary>
/// A stored hash made with weaker settings is upgraded when its owner signs in. Identity's own CheckPasswordAsync does that by
/// rewriting the whole user row (and the security stamp); the login now writes the hash column alone, inside the account's turn.
/// </summary>
public class PasswordUpgradeTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static string WeakHash(string password) =>
        new PasswordHasher<ApplicationUser>(Options.Create(new PasswordHasherOptions { IterationCount = 10_000 })).HashPassword(null!, password);

    private async Task SetHashAsync(Guid userId, string hash)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, hash));
    }

    private async Task<(string? Hash, string? Stamp, int Failed, DateTimeOffset? LockoutEnd)> RowAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.PasswordHash, u.SecurityStamp, u.AccessFailedCount, u.LockoutEnd }).SingleAsync();
        return (row.PasswordHash, row.SecurityStamp, row.AccessFailedCount, row.LockoutEnd);
    }

    private async Task<(ApiClient Client, UserProfile User, string Password)> NewUserAsync()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var password = TestSecrets.Password();
        return (client, await client.CreateUserAsync(admin, Role.Viewer, password), password);
    }

    [SqlServerFact]
    public async Task A_hash_made_with_weaker_settings_is_upgraded_on_login_without_ending_any_session()
    {
        var (client, user, password) = await NewUserAsync();
        var session = await client.LoginAsync(user.Email, password);
        var weak = WeakHash(password);
        new PasswordHasher<ApplicationUser>().VerifyHashedPassword(null!, weak, password)
            .ShouldBe(PasswordVerificationResult.SuccessRehashNeeded); // the test really exercises the upgrade path
        await SetHashAsync(user.Id, weak);
        var before = await RowAsync(user.Id);

        var login = await client.LoginAsync(user.Email, password);

        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var after = await RowAsync(user.Id);
        after.Hash.ShouldNotBe(weak);
        new PasswordHasher<ApplicationUser>().VerifyHashedPassword(null!, after.Hash!, password).ShouldBe(PasswordVerificationResult.Success);
        after.Stamp.ShouldBe(before.Stamp); // the security stamp is untouched, so nobody is signed out by an upgrade
        (await client.GetAsync("/api/me", session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.LoginAsync(user.Email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK); // and the new hash works
    }

    [SqlServerFact]
    public async Task A_wrong_password_never_upgrades_the_hash()
    {
        var (client, user, password) = await NewUserAsync();
        var weak = WeakHash(password);
        await SetHashAsync(user.Id, weak);

        (await client.LoginAsync(user.Email, "Wrong-Passw0rd-1")).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await RowAsync(user.Id)).Hash.ShouldBe(weak);
    }

    [SqlServerFact]
    public async Task An_upgrade_racing_a_lock_out_never_erases_the_lock()
    {
        // The stale-row scenario: the login read the user while the account was open, hashed (and wanted to upgrade the hash),
        // and meanwhile another request locked the account. Writing the whole row back would have erased that lock.
        var (client, user, password) = await NewUserAsync();
        var weak = WeakHash(password);
        await SetHashAsync(user.Id, weak);
        for (var i = 0; i < 2; i++)
        {
            await client.LoginAsync(user.Email, $"Wrong-Passw0rd-{i}");
        }

        var gate = factory.Services.GetRequiredService<LoginAttemptGate>();
        var held = await gate.EnterAsync(user.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        held.ShouldNotBeNull();
        var login = client.LoginAsync(user.Email, password);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (gate.Interested(user.Id) < 2)
        {
            login.IsCompleted.ShouldBeFalse("the login finished instead of waiting for its turn");
            (DateTime.UtcNow < deadline).ShouldBeTrue("the login never reached the queue");
            await Task.Delay(10);
        }

        var lockedUntil = DateTimeOffset.UtcNow.AddMinutes(15);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, lockedUntil));
        }

        held.Dispose();
        (await login).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var row = await RowAsync(user.Id);
        row.LockoutEnd.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow); // the lock survived
        row.Failed.ShouldBe(2);
        row.Hash.ShouldBe(weak); // and the discarded success upgraded nothing
    }
}
