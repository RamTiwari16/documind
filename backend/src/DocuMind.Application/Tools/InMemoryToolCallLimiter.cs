using System.Collections.Concurrent;
using DocuMind.Application.Abstractions;

namespace DocuMind.Application.Tools;

/// <summary>
/// The per-token call counter, in memory (one API process: a restart forgets the counts, which at worst gives a token five more calls inside
/// its two minutes). Entries are forgotten when their token has expired, and when far too many live tokens are tracked a NEW token is
/// refused rather than remembered: a flood cannot make this grow without bound, and a token that is already tracked keeps its budget.
/// </summary>
public sealed class InMemoryToolCallLimiter(IToolSettings settings, IClock clock) : IToolCallLimiter
{
    /// <summary>More live tokens than this at once is not a real load (a token lives two minutes and each turn has one).</summary>
    public const int MaxTrackedTokens = 100_000;

    private static readonly TimeSpan PurgeEvery = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private DateTimeOffset _nextPurge = DateTimeOffset.MinValue;

    /// <summary>How many tokens are being counted right now.</summary>
    public int TrackedTokens => _entries.Count;

    public bool TryAcquire(string tokenId, DateTimeOffset tokenExpiresAt)
    {
        var now = clock.UtcNow;
        lock (_gate)
        {
            if (now >= _nextPurge)
            {
                foreach (var (id, entry) in _entries)
                {
                    if (entry.ExpiresAt <= now)
                    {
                        _entries.TryRemove(id, out _);
                    }
                }

                _nextPurge = now + PurgeEvery;
            }

            if (!_entries.TryGetValue(tokenId, out var current))
            {
                if (_entries.Count >= MaxTrackedTokens)
                {
                    return false;
                }

                _entries[tokenId] = new Entry(1, tokenExpiresAt);
                return settings.MaxCallsPerToken >= 1;
            }

            if (current.Calls >= settings.MaxCallsPerToken)
            {
                return false;
            }

            _entries[tokenId] = current with { Calls = current.Calls + 1 };
            return true;
        }
    }

    private sealed record Entry(int Calls, DateTimeOffset ExpiresAt);
}
