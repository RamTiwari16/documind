using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Chats;

public sealed class AiServiceOptions
{
    public const string SectionName = "AiService";

    /// <summary>The AI service, for example <c>http://ai-service:8000</c> (reachable only on the internal network).</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// The shared secret of the internal API (<c>X-Internal-Api-Key</c>). It lives in user-secrets or the environment, never in
    /// a file in git, and is never logged.
    /// </summary>
    public string InternalApiKey { get; set; } = string.Empty;

    /// <summary>How long a connection attempt may take. Failing fast means a down AI service is a quick 502, not a hung request.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the AI service may be silent, before the first byte and between two events. A connection that goes quiet must not
    /// hold a request, a stream slot and a database scope for ever. The default (5 minutes) outlasts the longest legitimate silence
    /// of the AI service with its default settings, about 248 seconds before the first event once tools are on (M6): the query rewrite (10 s), the tool
    /// loop (about 10 s), the search (5 s allowance), three Gemini attempts (3 x 30 s) with their back-off (3 s), then the Ollama fallback (120 s).
    /// A shorter limit would cut the fallback off.
    /// </summary>
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The most bytes one turn may read from the AI service. The idle limit only bounds silence, so on its own a stream that never
    /// pauses (or one enormous line) could use memory for as long as it likes. Exceeding it is a protocol failure.
    /// </summary>
    public long MaxStreamBytes { get; set; } = 1024 * 1024;

    /// <summary>The most events one turn may receive (empty ones included: a flood of them would keep the idle timer alive for ever).</summary>
    public int MaxEvents { get; set; } = 10_000;

    /// <summary>The longest a whole turn may take, however steadily events arrive. Must be longer than <see cref="StreamIdleTimeout"/>.</summary>
    public TimeSpan MaxTurnDuration { get; set; } = TimeSpan.FromMinutes(10);
}

internal sealed class AiServiceOptionsValidator : IValidateOptions<AiServiceOptions>
{
    public const int MinKeyLength = 32;

    public ValidateOptionsResult Validate(string? name, AiServiceOptions options)
    {
        var failures = new List<string>();

        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) ||
            url.Query.Length > 0 ||
            url.Fragment.Length > 0 ||
            url.UserInfo.Length > 0)
        {
            failures.Add("AiService:BaseUrl must be an absolute http(s) URL such as http://ai-service:8000 (no query, fragment or credentials).");
        }

        // The text never repeats the configured value: it is a secret.
        if (string.IsNullOrWhiteSpace(options.InternalApiKey) || options.InternalApiKey.Length < MinKeyLength)
        {
            failures.Add($"AiService:InternalApiKey must be set to at least {MinKeyLength} characters (see INTERNAL_API_KEY in .env.example).");
        }

        if (options.ConnectTimeout < TimeSpan.FromMilliseconds(100) || options.ConnectTimeout > TimeSpan.FromMinutes(1))
        {
            failures.Add("AiService:ConnectTimeout must be between 100 ms and one minute.");
        }

        if (options.StreamIdleTimeout < TimeSpan.FromSeconds(1) || options.StreamIdleTimeout > TimeSpan.FromMinutes(10))
        {
            failures.Add("AiService:StreamIdleTimeout must be between one second and 10 minutes.");
        }

        if (options.MaxStreamBytes is < 1024 or > 64L * 1024 * 1024)
        {
            failures.Add("AiService:MaxStreamBytes must be between 1 KiB and 64 MiB.");
        }

        if (options.MaxEvents is < 1 or > 1_000_000)
        {
            failures.Add("AiService:MaxEvents must be between 1 and 1,000,000.");
        }

        if (options.MaxTurnDuration <= options.StreamIdleTimeout || options.MaxTurnDuration > TimeSpan.FromHours(1))
        {
            failures.Add("AiService:MaxTurnDuration must be longer than AiService:StreamIdleTimeout and at most one hour.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
