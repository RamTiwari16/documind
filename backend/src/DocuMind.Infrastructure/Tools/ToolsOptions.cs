using DocuMind.Application.Tools;
using DocuMind.Domain.Contracts.Tools;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Tools;

/// <summary>Bound from the "Tools" section. The signing key comes from user-secrets or the environment, never from a file in git.</summary>
public sealed class ToolsOptions
{
    public const string SectionName = "Tools";

    /// <summary>
    /// Signs the context tokens (<c>Tools:ContextTokenKey</c>). At least 32 characters and DIFFERENT from <c>Jwt:SigningKey</c> (a context token
    /// must never pass as an access token) and from <c>AiService:InternalApiKey</c> (the AI service holds that one and must not be able to
    /// make tokens).
    /// </summary>
    public string ContextTokenKey { get; set; } = string.Empty;

    /// <summary>How long a context token lives, in seconds. Never more than 120 (spec 5.2).</summary>
    public int ContextTokenSeconds { get; set; } = ToolLimits.MaxContextTokenSeconds;

    /// <summary>The most calls one token may make.</summary>
    public int MaxCallsPerToken { get; set; } = 5;

    /// <summary>
    /// How long one tool may run, in seconds. The spec limit is 10 and the AI service gives up at 10, so the default is SHORTER (8): the
    /// answer the AI service normally sees is this side's 504, with its audit row, rather than a dropped connection.
    /// </summary>
    public int ToolTimeoutSeconds { get; set; } = 8;

    /// <summary>
    /// The shared secret the AI service sends in <c>X-Internal-Api-Key</c>. NOT a setting of this section: it is copied from
    /// <c>AiService:InternalApiKey</c> when the options are built (one secret, one place), so this module need not know the chat module's options.
    /// </summary>
    public string InternalApiKey { get; set; } = string.Empty;

    /// <summary>The signing key of the access tokens, copied from <c>Jwt:SigningKey</c> the same way, only to check that the two keys differ.</summary>
    public string AccessTokenKey { get; set; } = string.Empty;
}

public sealed class ToolSettings(IOptions<ToolsOptions> options) : IToolSettings
{
    public string InternalApiKey { get; } = options.Value.InternalApiKey;

    public int MaxCallsPerToken { get; } = options.Value.MaxCallsPerToken;

    public TimeSpan ToolTimeout { get; } = TimeSpan.FromSeconds(options.Value.ToolTimeoutSeconds);
}

/// <summary>
/// Start-up guard for the context-token key, in the spirit of the one for the access-token key: the API refuses to start with a key that is
/// missing, short, low in variety, or the same as another secret it must differ from. The messages name the settings, never their values.
/// </summary>
public sealed class ToolsOptionsValidator : IValidateOptions<ToolsOptions>
{
    public const int MinKeyLength = 32;

    public ValidateOptionsResult Validate(string? name, ToolsOptions options)
    {
        var failures = new List<string>();
        var key = options.ContextTokenKey;

        if (string.IsNullOrWhiteSpace(key))
        {
            failures.Add("Tools:ContextTokenKey is not set. Generate one (64 hex characters) and store it in user-secrets or .env (TOOLS_CONTEXT_TOKEN_KEY).");
        }
        else
        {
            if (key.Length < MinKeyLength)
            {
                failures.Add($"Tools:ContextTokenKey must be at least {MinKeyLength} characters.");
            }

            if (key.Distinct().Count() < 8)
            {
                failures.Add("Tools:ContextTokenKey looks like a placeholder. Use random bytes, for example 64 hex characters.");
            }

            if (string.Equals(key, options.AccessTokenKey, StringComparison.Ordinal))
            {
                failures.Add("Tools:ContextTokenKey must differ from Jwt:SigningKey, so a context token can never pass as an access token.");
            }

            if (string.Equals(key, options.InternalApiKey, StringComparison.Ordinal))
            {
                failures.Add("Tools:ContextTokenKey must differ from AiService:InternalApiKey: the AI service holds that one and must not be able to make context tokens.");
            }
        }

        if (options.ContextTokenSeconds is < 1 or > ToolLimits.MaxContextTokenSeconds)
        {
            failures.Add($"Tools:ContextTokenSeconds must be between 1 and {ToolLimits.MaxContextTokenSeconds}.");
        }

        if (options.MaxCallsPerToken is < 1 or > 20)
        {
            failures.Add("Tools:MaxCallsPerToken must be between 1 and 20.");
        }

        if (options.ToolTimeoutSeconds is < 1 or > 10)
        {
            failures.Add("Tools:ToolTimeoutSeconds must be between 1 and 10.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
