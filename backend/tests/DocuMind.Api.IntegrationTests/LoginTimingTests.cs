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

    private static async Task<(double Real, double Unknown, double Locked)> MeasureAsync(ApiClient client, string adminToken)
    {
        List<double> real = [];
        List<double> unknown = [];
        List<double> locked = [];

        for (var round = 0; round < WarmUpRounds + MeasuredRounds; round++)
        {
            var measured = round >= WarmUpRounds;

            var open = await client.CreateUserAsync(adminToken, Role.Viewer, TestSecrets.Password()); // 2 of 5 attempts used, nobody locked
            var realTime = await PairAsync(client, open.Email);

            var ghostTime = await PairAsync(client, $"ghost-{Guid.NewGuid():N}@documind.test");

            var closed = await client.CreateUserAsync(adminToken, Role.Viewer, TestSecrets.Password());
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

        return (Median(real), Median(unknown), Median(locked));
    }

    // The three medians must stay within max(35% of their own median, 40 ms) of each other. The design that held the gate during
    // the hash measured +90% (about 80 ms); honest noise and the accepted residual are about 10 to 16 ms. The floor keeps a fast
    // machine from failing on a handful of milliseconds, the percentage keeps a slow one from failing on proportional noise.
    private static (bool Within, double Spread, double Tolerance) Compare((double Real, double Unknown, double Locked) m)
    {
        double[] all = [m.Real, m.Unknown, m.Locked];
        var spread = all.Max() - all.Min();
        var tolerance = Math.Max(0.35 * Median([.. all]), 40);
        return (spread <= tolerance, spread, tolerance);
    }

    [SqlServerFact]
    public async Task Two_simultaneous_wrong_guesses_take_as_long_for_a_real_account_as_for_an_unknown_or_a_locked_one()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);

        // One retry of the whole measurement: a single noisy minute (a CI neighbour, a GC pause) must not delete the guard, but a
        // real regression is there in both attempts.
        (bool Within, double Spread, double Tolerance) verdict = default;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var m = await MeasureAsync(client, admin);
            verdict = Compare(m);
            output.WriteLine($"attempt {attempt}, simultaneous pair, median of {MeasuredRounds}: real {m.Real:F0} ms, unknown {m.Unknown:F0} ms, locked {m.Locked:F0} ms (spread {verdict.Spread:F0} ms, allowed {verdict.Tolerance:F0} ms)");
            if (verdict.Within)
            {
                return;
            }
        }

        verdict.Within.ShouldBeTrue($"the three cases are told apart by latency: spread {verdict.Spread:F0} ms, allowed {verdict.Tolerance:F0} ms (twice)");
    }
}
