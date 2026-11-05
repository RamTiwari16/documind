using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Identity;

/// <summary>Bound from the "Jwt" section. The signing key comes from user-secrets or the environment, never from a file in git.</summary>
public sealed class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = "documind";

    public string Audience { get; set; } = "documind-api";

    public string SigningKey { get; set; } = string.Empty;

    [Range(1, 60)]
    public int AccessTokenMinutes { get; set; } = 15;
}

/// <summary>Bound from the "Auth" section.</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    [Range(1, 30)]
    public int RefreshTokenDays { get; set; } = 7;

    /// <summary>Absolute limit for one login however often it is refreshed (rotation otherwise extends a session for ever).</summary>
    [Range(1, 365)]
    public int MaxSessionDays { get; set; } = 30;

    /// <summary>
    /// How long a login attempt waits for its turn on one account (a turn is a few milliseconds of SQL) before it is refused
    /// without acting. Only a flood against a single account can reach it; the default is deliberately generous.
    /// </summary>
    public TimeSpan LoginQueueWait { get; set; } = TimeSpan.FromSeconds(10);
}

public sealed class AuthOptionsValidator : IValidateOptions<AuthOptions>
{
    public static readonly TimeSpan MinLoginQueueWait = TimeSpan.FromMilliseconds(100);

    public static readonly TimeSpan MaxLoginQueueWait = TimeSpan.FromSeconds(60);

    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        var failures = new List<string>();

        if (options.MaxSessionDays < options.RefreshTokenDays)
        {
            failures.Add("Auth:MaxSessionDays must be at least Auth:RefreshTokenDays.");
        }

        if (options.LoginQueueWait < MinLoginQueueWait || options.LoginQueueWait > MaxLoginQueueWait)
        {
            failures.Add($"Auth:LoginQueueWait must be between {MinLoginQueueWait} and {MaxLoginQueueWait}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Startup guard for the signing key (carried over from the M0 security review): the API refuses to start with a key that
/// is missing, short, or looks like a placeholder, instead of silently signing tokens with something guessable.
/// </summary>
public sealed class JwtOptionsValidator : IValidateOptions<JwtOptions>
{
    public const int MinKeyBytes = 32;

    private static readonly string[] PlaceholderMarkers =
        ["changeme", "change-me", "change_me", "placeholder", "secret", "password", "example", "your-", "your_", "replace", "default", "test-key"];

    public ValidateOptionsResult Validate(string? name, JwtOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.Issuer) || string.IsNullOrWhiteSpace(options.Audience))
        {
            failures.Add("Jwt:Issuer and Jwt:Audience must be set.");
        }

        var key = options.SigningKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            failures.Add("Jwt:SigningKey is not set. Generate one (64 hex characters) and store it in user-secrets or .env.");
        }
        else
        {
            if (Encoding.UTF8.GetByteCount(key) < MinKeyBytes)
            {
                failures.Add($"Jwt:SigningKey must be at least {MinKeyBytes} bytes.");
            }

            if (key.Distinct().Count() < 8 || PlaceholderMarkers.Any(m => key.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                failures.Add("Jwt:SigningKey looks like a placeholder. Use random bytes, for example 64 hex characters.");
            }
        }

        if (options.AccessTokenMinutes is < 1 or > 60)
        {
            failures.Add("Jwt:AccessTokenMinutes must be between 1 and 60.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
