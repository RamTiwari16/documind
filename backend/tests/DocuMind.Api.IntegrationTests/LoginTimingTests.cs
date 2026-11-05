using DocuMind.Domain.Contracts.Identity;
using Xunit.Abstractions;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Tests that compare latencies run one at a time, with no other test class running (xUnit runs such a collection alone).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RunsAlone
{
    public const string Name = "Timing comparisons (run alone)";
}

/// <summary>
/// "Does this email exist?" and "is this account locked?" must not be readable from how long a login takes, even for a client
/// that sends two guesses at the same moment (the first lock-out design held a per-account turn DURING the password hash, so a
/// simultaneous pair against a real account took about twice as long as the same pair against an unknown email).
/// The comparison is relative (the same machine, the same minute), so it holds on slow CI hardware too. It runs ALONE (the
/// collection below disables parallelism): other test classes hashing passwords at the same moment would make the machine
/// noisy enough to blur a gap of a few dozen milliseconds in either direction.
/// </summary>
[Collection(RunsAlone.Name)]
public class LoginTimingTests(ApiFactory factory, ITestOutputHelper output) : IClassFixture<ApiFactory>
{
    private const int WarmUpRounds = 2;
    private const int MeasuredRounds = 10;

    private static async Task<double> PairAsync(ApiClient client, string email)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(client.LoginAsync(email, "Wrong-Passw0rd-1"), client.LoginAsync(email, "Wrong-Passw0rd-2"));
        return clock.Elapsed.TotalMilliseconds;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    [SqlServerFact]
    public async Task Two_simultaneous_wrong_guesses_take_as_long_for_a_real_account_as_for_an_unknown_or_a_locked_one()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);

        List<double> real = [];
        List<double> unknown = [];
        List<double> locked = [];

        for (var round = 0; round < WarmUpRounds + MeasuredRounds; round++)
        {
            var measured = round >= WarmUpRounds;

            var open = await client.CreateUserAsync(admin, Role.Viewer, TestSecrets.Password()); // 2 of 5 attempts used, nobody locked
            var realTime = await PairAsync(client, open.Email);

            var ghostTime = await PairAsync(client, $"ghost-{Guid.NewGuid():N}@documind.test");

            var closed = await client.CreateUserAsync(admin, Role.Viewer, TestSecrets.Password());
            for (var i = 0; i < 5; i++)
            {
                await client.LoginAsync(closed.Email, $"Wrong-Passw0rd-lock-{i}");
            }

            var lockedTime = await PairAsync(client, closed.Email);

            if (measured)
            {
                real.Add(realTime);
                unknown.Add(ghostTime);
                locked.Add(lockedTime);
            }
        }

        var baseline = Median(unknown);
        output.WriteLine($"simultaneous pair, median of {MeasuredRounds}: real {Median(real):F0} ms, unknown {baseline:F0} ms, locked {Median(locked):F0} ms");
        var tolerance = 0.35 * baseline; // the held-gate design measured about +90% here; honest noise is a few percent
        Math.Abs(Median(real) - baseline).ShouldBeLessThan(tolerance, $"real {Median(real):F0} ms, unknown {baseline:F0} ms");
        Math.Abs(Median(locked) - baseline).ShouldBeLessThan(tolerance, $"locked {Median(locked):F0} ms, unknown {baseline:F0} ms");
    }
}
