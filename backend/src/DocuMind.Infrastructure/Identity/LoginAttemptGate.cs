namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// Lets only ONE password check per account run at a time (within this process). That is what makes the lock-out exact:
/// guesses for an account are evaluated one after another, each failure is counted before the next guess is looked at, and the
/// fifth failure sets the lock before the sixth guess can start. A burst of 40 parallel guesses therefore evaluates five and
/// refuses the rest unchecked, while a burst of parallel CORRECT logins is simply served one by one, each succeeding and
/// resetting the counter. Nothing is reserved in advance, so a cancelled or crashed request leaves no half-used state.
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

    /// <summary>Waits for this account's turn. Null when the wait ran out (the caller refuses the attempt unchecked).</summary>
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
