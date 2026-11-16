using System.Text.Json;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>One server-sent event as the client sees it.</summary>
public sealed record SseEvent(string Name, JsonElement Data, string Raw);

/// <summary>
/// Reads server-sent events the way a strict client does and FAILS on anything that is not the framing of the contract:
/// <c>event: name</c> then ONE line <c>data: json</c> then a blank line. A test that uses it has therefore also checked the framing.
/// </summary>
public static class Sse
{
    public static async Task<List<SseEvent>> ReadAllAsync(HttpResponseMessage response) => Parse(await response.Content.ReadAsStringAsync());

    public static List<SseEvent> Parse(string body)
    {
        body.EndsWith("\n\n", StringComparison.Ordinal).ShouldBeTrue("every event ends with a blank line");
        var events = new List<SseEvent>();
        foreach (var frame in body[..^2].Split("\n\n"))
        {
            events.Add(ParseFrame(frame));
        }

        return events;
    }

    private static SseEvent ParseFrame(string frame)
    {
        var lines = frame.Split('\n');
        lines.Length.ShouldBe(2, $"an event is exactly an event line and a data line, got: {frame}");
        lines[0].ShouldStartWith("event: ");
        lines[1].ShouldStartWith("data: ");
        return new SseEvent(lines[0]["event: ".Length..], JsonDocument.Parse(lines[1]["data: ".Length..]).RootElement.Clone(), frame);
    }

    /// <summary>The next event of a stream that is still open, or a failure when none arrives within the time.</summary>
    public static async Task<SseEvent> ReadNextAsync(StreamReader reader, TimeSpan? timeout = null)
    {
        using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
        var lines = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(limit.Token) ?? throw new InvalidOperationException("The stream ended before the next event.");
            if (line.Length == 0)
            {
                return ParseFrame(string.Join('\n', lines));
            }

            lines.Add(line);
        }
    }

    public static string Names(IEnumerable<SseEvent> events) => string.Join(",", events.Select(e => e.Name));
}
