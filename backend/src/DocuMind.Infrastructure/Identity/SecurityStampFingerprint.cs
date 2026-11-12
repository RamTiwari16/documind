using System.Security.Cryptography;
using System.Text;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// What goes into the access token instead of the raw ASP.NET Identity security stamp: a SHA-256 of it. The client can read
/// its own token, and the raw stamp is a server-side secret in Identity's model, so the token carries only a fingerprint that
/// cannot be turned back into the stamp.
/// </summary>
public static class SecurityStampFingerprint
{
    public static string Of(string stamp) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));

    /// <summary>Constant-time comparison of a token's claim with the user's current stamp.</summary>
    public static bool Matches(string claim, string currentStamp) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(claim), Encoding.UTF8.GetBytes(Of(currentStamp)));
}
