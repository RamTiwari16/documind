namespace DocuMind.Domain.Outbox;

/// <summary>
/// A message that must reach the broker, written in the same transaction as the change it announces (the outbox pattern):
/// the change and its message commit together or not at all, and a dispatcher publishes the message afterwards, at least once.
/// </summary>
public sealed class OutboxMessage
{
    public const int MaxTypeLength = 100;
    public const int MaxErrorLength = 500;

    private const int BackoffCapSeconds = 300;

    private OutboxMessage()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The routing key, for example <c>document.uploaded</c>.</summary>
    public string Type { get; private set; } = string.Empty;

    public string PayloadJson { get; private set; } = string.Empty;

    public DateTimeOffset OccurredAt { get; private set; }

    public DateTimeOffset? ProcessedAt { get; private set; }

    public int Attempts { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Not published before this moment: a failing publish backs off instead of hammering a broker that is down.</summary>
    public DateTimeOffset NextAttemptAt { get; private set; }

    public static OutboxMessage Create(string type, string payloadJson, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(type.Length, MaxTypeLength);

        return new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = type,
            PayloadJson = payloadJson,
            OccurredAt = now,
            NextAttemptAt = now,
        };
    }

    public bool IsDue(DateTimeOffset now) => ProcessedAt is null && NextAttemptAt <= now;

    public void MarkProcessed(DateTimeOffset now) => ProcessedAt = now;

    /// <summary>The wait doubles with every failure (2 s, 4 s, 8 s ...) up to five minutes.</summary>
    public void RecordFailure(string error, DateTimeOffset now)
    {
        Attempts++;
        LastError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        var seconds = Math.Min(1 << Math.Min(Attempts, 9), BackoffCapSeconds);
        NextAttemptAt = now.AddSeconds(seconds);
    }
}
