using System.Buffers.Binary;
using DocuMind.Api.Identity;
using DocuMind.Application.Audit;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>One second of patience for a turn (the default is 10 s, the smallest allowed is 1 s), so the "waited too long" branch can be exercised.</summary>
public sealed class ShortLoginQueueApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Auth:LoginQueueWait"] = "00:00:01",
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
        var held = await gate.EnterAsync(user.Id, TimeSpan.FromSeconds(10), CancellationToken.None);
        held.ShouldNotBeNull();

        // The right password, but the turn never comes within the wait: refused, and the result of the hash is not used.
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
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromSeconds(1) }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromMilliseconds(999) }).Failed.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.Zero }).Failed.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { LoginQueueWait = TimeSpan.FromSeconds(61) }).Failed.ShouldBeTrue();
    }
}

/// <summary>
/// Wraps the real hasher to count hashes and to run a hook in the middle of a verification, so a test can change the database
/// "while the password is being hashed".
/// </summary>
public sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
{
    private readonly PasswordHasher<ApplicationUser> _inner = new();
    private Action? _duringNextVerify;
    private int _hashCalls;

    /// <summary>How many times a NEW hash was made (verifications are not counted).</summary>
    public int HashCalls => Volatile.Read(ref _hashCalls);

    /// <summary>Runs once, inside the next verification (that is: while the attempt is hashing, before it asks for its turn).</summary>
    public void RunDuringNextVerify(Action action) => Volatile.Write(ref _duringNextVerify, action);

    public string HashPassword(ApplicationUser user, string password)
    {
        Interlocked.Increment(ref _hashCalls);
        return _inner.HashPassword(user, password);
    }

    public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
    {
        Interlocked.Exchange(ref _duringNextVerify, null)?.Invoke();
        return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}

public sealed class CountingHasherApiFactory : ApiFactory
{
    public CountingPasswordHasher Hasher { get; } = new();

    protected override void ConfigureExtraServices(IServiceCollection services)
    {
        services.RemoveAll<IPasswordHasher<ApplicationUser>>();
        services.AddSingleton<IPasswordHasher<ApplicationUser>>(Hasher);
    }
}

/// <summary>
/// A stored hash made with weaker settings is upgraded when its owner signs in. Identity's own CheckPasswordAsync does that by
/// rewriting the whole user row (and the security stamp); the login now writes the hash column alone, after the account's turn,
/// and only for an attempt that was acted on.
/// </summary>
public class PasswordUpgradeTests(CountingHasherApiFactory factory) : IClassFixture<CountingHasherApiFactory>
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
        var user = await client.CreateUserAsync(admin, Role.Viewer, password);
        // The shared dummy hash is made on first use; do that now so it is not counted as a hash made by a test attempt.
        await client.LoginAsync($"warm-up-{Guid.NewGuid():N}@documind.test", "Wrong-Passw0rd-0");
        return (client, user, password);
    }

    private static async Task WaitUntilQueuedAsync(LoginAttemptGate gate, Guid userId, Task<LoginResult> login)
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
    public async Task A_hash_made_with_weaker_settings_is_upgraded_once_on_login_without_ending_any_session()
    {
        var (client, user, password) = await NewUserAsync();
        var session = await client.LoginAsync(user.Email, password);
        var weak = WeakHash(password);
        new PasswordHasher<ApplicationUser>().VerifyHashedPassword(null!, weak, password)
            .ShouldBe(PasswordVerificationResult.SuccessRehashNeeded); // the test really exercises the upgrade path
        await SetHashAsync(user.Id, weak);
        var before = await RowAsync(user.Id);
        var hashesBefore = factory.Hasher.HashCalls;

        var login = await client.LoginAsync(user.Email, password);

        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (factory.Hasher.HashCalls - hashesBefore).ShouldBe(1); // exactly one new hash
        var after = await RowAsync(user.Id);
        after.Hash.ShouldNotBe(weak);
        new PasswordHasher<ApplicationUser>().VerifyHashedPassword(null!, after.Hash!, password).ShouldBe(PasswordVerificationResult.Success);
        after.Stamp.ShouldBe(before.Stamp); // the security stamp is untouched, so nobody is signed out by an upgrade
        (await client.GetAsync("/api/me", session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.LoginAsync(user.Email, password)).Response.StatusCode.ShouldBe(HttpStatusCode.OK); // and the new hash works
        (factory.Hasher.HashCalls - hashesBefore).ShouldBe(1); // a current hash is not upgraded again
    }

    [SqlServerFact]
    public async Task A_wrong_password_never_upgrades_the_hash()
    {
        var (client, user, password) = await NewUserAsync();
        var weak = WeakHash(password);
        await SetHashAsync(user.Id, weak);
        var hashesBefore = factory.Hasher.HashCalls;

        (await client.LoginAsync(user.Email, "Wrong-Passw0rd-1")).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await RowAsync(user.Id)).Hash.ShouldBe(weak);
        factory.Hasher.HashCalls.ShouldBe(hashesBefore);
    }

    [SqlServerFact]
    public async Task A_correct_password_arriving_after_the_lock_changes_nothing_and_costs_no_second_hash()
    {
        // The attempt hashed while the account was open, but has its turn only after the lock was set: its result is thrown
        // away. That includes the hash upgrade, which is neither written nor even computed (computing it before the turn would
        // make the discarded correct guess the slowest of a burst, a latency signal that the password was right).
        var (client, user, password) = await NewUserAsync();
        var weak = WeakHash(password);
        await SetHashAsync(user.Id, weak);
        for (var i = 0; i < 2; i++)
        {
            await client.LoginAsync(user.Email, $"Wrong-Passw0rd-{i}");
        }

        var hashesBefore = factory.Hasher.HashCalls;
        var gate = factory.Services.GetRequiredService<LoginAttemptGate>();
        var held = await gate.EnterAsync(user.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        held.ShouldNotBeNull();
        var login = client.LoginAsync(user.Email, password);
        await WaitUntilQueuedAsync(gate, user.Id, login);

        var lockedUntil = DateTimeOffset.UtcNow.AddMinutes(15);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, lockedUntil));
        }

        held.Dispose();
        (await login).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var row = await RowAsync(user.Id);
        row.LockoutEnd.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow);
        row.Failed.ShouldBe(2); // not reset by the discarded success
        row.Hash.ShouldBe(weak); // nothing upgraded
        (factory.Hasher.HashCalls - hashesBefore).ShouldBe(0); // and no second hash was spent on it
    }

    [SqlServerFact]
    public async Task A_lock_set_while_the_password_is_being_hashed_is_never_erased_by_the_upgrade()
    {
        // The stale-row scenario for real: the login read the user while the account was open, and the lock appears DURING the
        // hash. Identity's CheckPasswordAsync would then write its stale copy of the whole row back and erase the lock.
        var (client, user, password) = await NewUserAsync();
        var weak = WeakHash(password);
        await SetHashAsync(user.Id, weak);
        var lockedUntil = DateTimeOffset.UtcNow.AddMinutes(15);
        factory.Hasher.RunDuringNextVerify(() =>
        {
            using var scope = factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == user.Id)
                .ExecuteUpdate(s => s.SetProperty(u => u.LockoutEnd, lockedUntil));
        });

        var login = await client.LoginAsync(user.Email, password);

        login.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var row = await RowAsync(user.Id);
        row.LockoutEnd.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow); // the lock survived
        row.Hash.ShouldBe(weak);
    }
}

/// <summary>The timing equaliser must cost what a real check costs, whatever the hasher is configured to cost.</summary>
public class DummyPasswordHashTests
{
    private static uint IterationsIn(string identityV3Hash)
    {
        var bytes = Convert.FromBase64String(identityV3Hash);
        bytes[0].ShouldBe((byte)0x01); // format marker of Identity's V3 hashes
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(5, 4)); // iteration count is stored big-endian after marker and PRF
    }

    [Fact]
    public void The_dummy_hash_carries_the_iteration_count_the_registered_hasher_is_configured_with()
    {
        const int configured = 210_000; // not the default of 100,000
        var services = new ServiceCollection();
        services.AddSingleton<IPasswordHasher<ApplicationUser>>(
            new PasswordHasher<ApplicationUser>(Options.Create(new PasswordHasherOptions { IterationCount = configured })));
        using var provider = services.BuildServiceProvider();

        var dummy = new DummyPasswordHash(provider.GetRequiredService<IServiceScopeFactory>());

        IterationsIn(dummy.Value).ShouldBe((uint)configured);
        dummy.Value.ShouldBeSameAs(dummy.Value); // made once, not on every login
    }
}
