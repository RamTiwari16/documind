namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// "The start-up database work is over": the migrations have run (or were switched off) and the demo data is seeded. The hosted
/// jobs that read or write the database wait for it before their first round, because hosted services start in registration
/// order and the initializer is not the first of them (ADR-022). It is completed once, by <see cref="DatabaseInitializerHostedService"/>,
/// and never goes back.
/// </summary>
public sealed class DatabaseReadiness
{
    // true = ready, false = the start-up database work failed (the host is stopping; the jobs must not start).
    private readonly TaskCompletionSource<bool> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsReady => _outcome.Task is { IsCompletedSuccessfully: true, Result: true };

    public void MarkReady() => _outcome.TrySetResult(true);

    public void MarkFailed() => _outcome.TrySetResult(false);

    /// <summary>
    /// Waits until the database is ready. Returns <c>true</c> when it is; <c>false</c> when the start-up work failed or the wait
    /// was cancelled (shutdown), in which case the job should simply end. Never throws for cancellation.
    /// </summary>
    public async Task<bool> WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        if (_outcome.Task.IsCompleted)
        {
            return _outcome.Task.Result;
        }

        try
        {
            return await _outcome.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
