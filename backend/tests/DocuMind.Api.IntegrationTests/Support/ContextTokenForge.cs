using System.Security.Claims;
using System.Text;
using DocuMind.Infrastructure.Tools;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>Builds context tokens the way an attacker (or a bug) might: wrong key, wrong audience, expired, too long-lived, a claim missing.</summary>
internal static class ContextTokenForge
{
    public static string Forge(
        string key,
        Guid user,
        Guid? chat,
        DateTimeOffset issuedAt,
        TimeSpan lifetime,
        string audience = ContextTokenService.Audience,
        string? jti = "a-jti",
        string algorithm = SecurityAlgorithms.HmacSha256,
        string issuer = ContextTokenService.Issuer,
        IEnumerable<Claim>? extra = null)
    {
        var claims = new List<Claim> { new("sub", user.ToString()) };
        if (chat is { } chatId)
        {
            claims.Add(new Claim("chat", chatId.ToString()));
        }

        if (jti is not null)
        {
            claims.Add(new Claim("jti", jti));
        }

        claims.AddRange(extra ?? []);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = issuedAt.UtcDateTime,
            NotBefore = issuedAt.UtcDateTime,
            Expires = issuedAt.Add(lifetime).UtcDateTime,
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), algorithm),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
