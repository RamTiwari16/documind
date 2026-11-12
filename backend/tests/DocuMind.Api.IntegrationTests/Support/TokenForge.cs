using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>Builds access tokens the way an attacker (or a bug) might: wrong key, wrong audience, expired, unsigned, tampered.</summary>
internal static class TokenForge
{
    public sealed record Spec
    {
        public string Subject { get; init; } = Guid.NewGuid().ToString();

        public string Role { get; init; } = "Admin";

        public string? SecurityStamp { get; init; } = "stamp";

        public string Issuer { get; init; } = "documind";

        public string Audience { get; init; } = "documind-api";

        public DateTime NotBefore { get; init; } = DateTime.UtcNow.AddMinutes(-1);

        public DateTime Expires { get; init; } = DateTime.UtcNow.AddMinutes(10);

        public string Algorithm { get; init; } = SecurityAlgorithms.HmacSha256;
    }

    public static string Sign(Spec spec, string key)
    {
        var claims = new List<Claim>
        {
            new("sub", spec.Subject),
            new("email", "forged@documind.test"),
            new("name", "Forged"),
            new("role", spec.Role),
        };

        if (spec.SecurityStamp is not null)
        {
            claims.Add(new Claim("sstamp", spec.SecurityStamp));
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = spec.Issuer,
            Audience = spec.Audience,
            NotBefore = spec.NotBefore,
            Expires = spec.Expires,
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), spec.Algorithm),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    /// <summary>An unsigned token (alg "none") carrying admin claims.</summary>
    public static string Unsigned(Spec spec)
    {
        static string B64(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));

        var header = B64("""{"alg":"none","typ":"JWT"}""");
        var exp = new DateTimeOffset(spec.Expires).ToUnixTimeSeconds();
        var payload = B64($$"""{"sub":"{{spec.Subject}}","role":"{{spec.Role}}","sstamp":"x","iss":"{{spec.Issuer}}","aud":"{{spec.Audience}}","exp":{{exp}}}""");
        return $"{header}.{payload}.";
    }

    /// <summary>Takes a genuine token and swaps its payload for different claims, keeping the original signature.</summary>
    public static string TamperedPayload(string genuineToken, string find, string replace)
    {
        var parts = genuineToken.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1])).Replace(find, replace, StringComparison.Ordinal);
        return $"{parts[0]}.{Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload))}.{parts[2]}";
    }
}
