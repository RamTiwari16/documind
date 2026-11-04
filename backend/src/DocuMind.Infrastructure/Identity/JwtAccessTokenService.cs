using System.Security.Claims;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DocuMind.Infrastructure.Identity;

/// <summary>Creates the short-lived access JWT (HS256). Claim names are fixed here and read back by the API's bearer setup.</summary>
public sealed class JwtAccessTokenService(IOptions<JwtOptions> options, IClock clock) : IAccessTokenService
{
    public const string SecurityStampClaim = "sstamp";
    public const string RoleClaim = "role";
    public const string NameClaim = "name";

    private static readonly JsonWebTokenHandler Handler = new();

    public AccessToken Issue(UserAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);

        var settings = options.Value;
        var now = clock.UtcNow;
        var expires = now.AddMinutes(settings.AccessTokenMinutes);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey)), SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, account.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
                new Claim(JwtRegisteredClaimNames.Email, account.Email),
                new Claim(NameClaim, account.DisplayName),
                new Claim(RoleClaim, RoleNames.ToName(account.Role)),
                new Claim(SecurityStampClaim, SecurityStampFingerprint.Of(account.SecurityStamp)),
            ]),
        };

        return new AccessToken(Handler.CreateToken(descriptor), expires);
    }
}

public sealed class AuthSettings(IOptions<AuthOptions> options) : IAuthSettings
{
    public TimeSpan RefreshTokenLifetime { get; } = TimeSpan.FromDays(options.Value.RefreshTokenDays);

    public TimeSpan MaxSessionLifetime { get; } = TimeSpan.FromDays(options.Value.MaxSessionDays);
}
