using System.Security.Cryptography;
using System.Text;

namespace DocuMind.Domain.Identity;

/// <summary>
/// Creation and hashing of refresh-token values. The raw value goes to the client once; only its SHA-256 hash is stored.
/// A plain hash is enough because the value is 256 bits of randomness, so it cannot be guessed or brute-forced.
/// </summary>
public static class RefreshTokenSecret
{
    public const int ByteLength = 32;

    /// <summary>Length of the base64url text for 32 bytes (no padding).</summary>
    public const int RawLength = 43;

    public static string NewRaw() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(ByteLength))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static string Hash(string raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>Cheap shape check done before any database lookup, so junk never costs a query.</summary>
    public static bool LooksValid(string? raw) =>
        raw is { Length: RawLength } && raw.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
