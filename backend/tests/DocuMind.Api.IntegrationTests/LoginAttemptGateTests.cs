using DocuMind.Infrastructure.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>The per-account turn-taking that makes the lock-out exact (see LoginAttemptGate). Pure in-process logic, no database.</summary>
public class LoginAttemptGateTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Attempts_on_the_same_account_run_one_at_a_time()
    {
        var gate = new LoginAttemptGate();
        var account = Guid.NewGuid();
        var inside = 0;
        var maxInside = 0;

        await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            using var turn = await gate.EnterAsync(account, Plenty, CancellationToken.None);
            turn.ShouldNotBeNull();
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref maxInside, now);
            await Task.Delay(15);
            Interlocked.Decrement(ref inside);
        }));

        maxInside.ShouldBe(1);
        gate.TrackedAccounts.ShouldBe(0);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact]
    public async Task Different_accounts_never_wait_for_each_other()
    {
        var gate = new LoginAttemptGate();
        using var first = await gate.EnterAsync(Guid.NewGuid(), Plenty, CancellationToken.None);

        using var other = await gate.EnterAsync(Guid.NewGuid(), TimeSpan.FromMilliseconds(50), CancellationToken.None);

        other.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_wait_that_runs_out_returns_null_and_leaves_nothing_behind()
    {
        var gate = new LoginAttemptGate();
        var account = Guid.NewGuid();
        var holder = await gate.EnterAsync(account, Plenty, CancellationToken.None);

        var late = await gate.EnterAsync(account, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        late.ShouldBeNull();
        gate.TrackedAccounts.ShouldBe(1); // the holder is still there
        holder!.Dispose();
        gate.TrackedAccounts.ShouldBe(0);
    }

    [Fact]
    public async Task A_cancelled_wait_throws_and_leaves_nothing_behind()
    {
        var gate = new LoginAttemptGate();
        var account = Guid.NewGuid();
        var holder = await gate.EnterAsync(account, Plenty, CancellationToken.None);
        using var cancel = new CancellationTokenSource();

        var waiting = gate.EnterAsync(account, Plenty, cancel.Token);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        holder!.Dispose();
        gate.TrackedAccounts.ShouldBe(0);
    }

    [Fact]
    public async Task The_number_of_callers_for_an_account_counts_the_holder_and_everyone_waiting()
    {
        var gate = new LoginAttemptGate();
        var account = Guid.NewGuid();
        gate.Interested(account).ShouldBe(0);

        var holder = await gate.EnterAsync(account, Plenty, CancellationToken.None);
        var waiting = gate.EnterAsync(account, Plenty, CancellationToken.None);

        gate.Interested(account).ShouldBe(2);
        gate.Interested(Guid.NewGuid()).ShouldBe(0); // other accounts are not counted
        holder!.Dispose();
        using var second = await waiting;
        gate.Interested(account).ShouldBe(1);
    }

    [Fact]
    public async Task Releasing_twice_does_not_let_a_second_attempt_in_early_or_corrupt_the_count()
    {
        var gate = new LoginAttemptGate();
        var account = Guid.NewGuid();
        var first = await gate.EnterAsync(account, Plenty, CancellationToken.None);
        var second = gate.EnterAsync(account, Plenty, CancellationToken.None);

        first!.Dispose();
        first.Dispose(); // harmless
        using var turn = await second;

        turn.ShouldNotBeNull();
        gate.TrackedAccounts.ShouldBe(1);
    }
}
