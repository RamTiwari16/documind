namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// Lets only ONE login attempt per account at a time (within this process) do the cheap bookkeeping: re-read the lock, then reset
/// the counter or count the failure. The expensive password hash is NOT done inside the gate (it would make simultaneous attempts on
/// an existing account measurably slower than on an unknown or locked one). What makes the lock-out exact is that attempts take
/// turns acting on the result: each failure is counted before the next attempt looks at the lock, and the fifth failure sets the
/// lock before the sixth attempt can act. A burst of 40 parallel guesses therefore gets five answers and the rest are discarded as
/// locked, while a burst of parallel CORRECT logins is simply served one by one, each succeeding and resetting the counter.
/// Nothing is reserved in advance, so a cancelled or crashed request leaves no half-used state. A turn lasts a few milliseconds,
/// so even a flood drains quickly; an attempt that waits longer than its limit is refused (and audited as such) without acting.
/// Different accounts never wait for each other.
/// Scope: one API process. With several instances each could evaluate one guess at the same time, so the budget can exceed
/// five by at most the number of instances (the counter and the lock themselves stay atomic in SQL Server).
/// </summary>
public sealed class LoginAttemptGate
{
    private sealed class Entry : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);

        public int Interested; // callers waiting for, or holding, this account's turn

        public void Dispose() => Semaphore.Dispose();
    }

    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly object _sync = new();

    /// <summary>Accounts currently waited on or held. Back to zero when idle (nothing leaks per account).</summary>
    public int TrackedAccounts
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Callers currently waiting for, or holding, this account's turn (zero when nobody is). Lets a test wait for a queue to form.</summary>
    public int Interested(Guid accountId)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(accountId, out var entry) ? entry.Interested : 0;
        }
    }

    /// <summary>Waits for this account's turn. Null when the wait ran out (the caller refuses the attempt without acting on it).</summary>
    public async Task<IDisposable?> EnterAsync(Guid accountId, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(accountId, out entry!))
            {
                entry = new Entry();
                _entries[accountId] = entry;
            }

            entry.Interested++;
        }

        var entered = false;
        try
        {
            entered = await entry.Semaphore.WaitAsync(maxWait, cancellationToken);
        }
        finally
        {
            if (!entered)
            {
                Leave(accountId, entry, holdsTurn: false); // timed out or cancelled: give the bookkeeping back
            }
        }

        return entered ? new Turn(this, accountId, entry) : null;
    }

    private void Leave(Guid accountId, Entry entry, bool holdsTurn)
    {
        if (holdsTurn)
        {
            entry.Semaphore.Release();
        }

        lock (_sync)
        {
            if (--entry.Interested == 0)
            {
                _entries.Remove(accountId);
                entry.Dispose(); // nobody is waiting for or holding it any more
            }
        }
    }

    private sealed class Turn(LoginAttemptGate gate, Guid accountId, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Leave(accountId, entry, holdsTurn: true);
            }
        }
    }
}
