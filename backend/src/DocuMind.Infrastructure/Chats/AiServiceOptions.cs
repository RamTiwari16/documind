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
    /// How long the AI service may be silent, before the first byte and between two events. The whole answer has NO time limit
    /// (a long answer is not a failure), but a connection that goes quiet must not hold a request, a stream slot and a database
    /// scope for ever. Generous: retries, the fallback model and a slow first token all happen inside it.
    /// </summary>
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromMinutes(2);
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

        if (options.StreamIdleTimeout < TimeSpan.FromSeconds(1) || options.StreamIdleTimeout > TimeSpan.FromMinutes(30))
        {
            failures.Add("AiService:StreamIdleTimeout must be between one second and 30 minutes.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
