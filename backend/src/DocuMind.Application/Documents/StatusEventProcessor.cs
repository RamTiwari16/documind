namespace DocuMind.Application.Documents;

public enum StatusSettlement
{
    Ack,
    Retry,
    DeadLetter,
}

public readonly record struct StatusOutcome(StatusSettlement Settlement, TimeSpan Delay);

/// <summary>
/// Turns a <c>document.ingested</c> / <c>document.failed</c> message from the worker into a result (ADR-007) and decides what the
/// broker adapter must do with it. The same policy as the worker's: a message that cannot be read is dead-lettered (nobody
/// can fix it by retrying), anything else that goes wrong while applying it is retried with a growing delay, and the last
/// allowed attempt is dead-lettered. A dead-lettered status leaves the document Processing until the stuck-document sweeper
/// fails it, and a person can reprocess it.
/// </summary>
public sealed class StatusEventProcessor(IIngestionResultService results, int maxAttempts, TimeSpan retryBase, TimeSpan retryCap)
{
    public async Task<StatusOutcome> ProcessAsync(string routingKey, ReadOnlyMemory<byte> body, int attempt, CancellationToken cancellationToken)
    {
        try
        {
            return routingKey switch
            {
                IngestionRouting.Ingested => await ApplyIngestedAsync(body, cancellationToken),
                IngestionRouting.Failed => await ApplyFailedAsync(body, cancellationToken),
                _ => new StatusOutcome(StatusSettlement.DeadLetter, TimeSpan.Zero),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return attempt >= maxAttempts
                ? new StatusOutcome(StatusSettlement.DeadLetter, TimeSpan.Zero)
                : new StatusOutcome(StatusSettlement.Retry, DelayFor(attempt));
        }
    }

    private async Task<StatusOutcome> ApplyIngestedAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        var message = IngestionJson.Deserialize<DocumentIngestedMessage>(body.Span);
        if (message is null || message.DocumentId == Guid.Empty || message.ChunkCount < 0)
        {
            return new StatusOutcome(StatusSettlement.DeadLetter, TimeSpan.Zero);
        }

        await results.ApplyIngestedAsync(message.DocumentId, message.ChunkCount, message.InjectionFlags ?? [], cancellationToken);
        return new StatusOutcome(StatusSettlement.Ack, TimeSpan.Zero);
    }

    private async Task<StatusOutcome> ApplyFailedAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        var message = IngestionJson.Deserialize<DocumentFailedMessage>(body.Span);
        if (message is null || message.DocumentId == Guid.Empty || string.IsNullOrWhiteSpace(message.ErrorCode))
        {
            return new StatusOutcome(StatusSettlement.DeadLetter, TimeSpan.Zero);
        }

        await results.ApplyFailedAsync(message.DocumentId, message.ErrorCode, cancellationToken);
        return new StatusOutcome(StatusSettlement.Ack, TimeSpan.Zero);
    }

    private TimeSpan DelayFor(int attempt)
    {
        var delay = retryBase * Math.Pow(2, Math.Max(attempt - 1, 0));
        return delay < retryCap ? delay : retryCap;
    }
}
