using System.Text;

namespace DocuMind.Infrastructure.Messaging;

/// <summary>
/// Header values come back from RabbitMQ.Client in the wire types of whoever wrote them: text as bytes, numbers as whichever
/// integer width the sender used. Anything that is not what we expect counts as absent, never as an error, because a header is
/// input from outside.
/// </summary>
public static class RabbitMqHeaders
{
    private const int MaxPlausibleAttempt = 1000;
    private const int MaxCorrelationLength = 128;

    /// <summary>The delivery attempt (1 for a first delivery), from our own <c>x-attempt</c> header.</summary>
    public static int Attempt(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue(RabbitMqTopology.AttemptHeader, out var raw))
        {
            return 1;
        }

        long? value = raw switch
        {
            int number => number,
            long number => number,
            short number => number,
            byte number => number,
            _ => null,
        };

        return value is >= 1 and <= MaxPlausibleAttempt ? (int)value.Value : 1;
    }

    public static string? CorrelationId(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue(RabbitMqTopology.CorrelationHeader, out var raw))
        {
            return null;
        }

        var text = raw switch
        {
            string value => value,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => null,
        };

        return string.IsNullOrWhiteSpace(text) || text.Length > MaxCorrelationLength ? null : text;
    }
}
