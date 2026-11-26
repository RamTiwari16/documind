using System.Globalization;
using System.Security.Claims;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Domain.Contracts.Tools;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DocuMind.Infrastructure.Tools;

/// <summary>
/// Issues and validates the context token (HS256 JWT) with its OWN key and audience, so it is never accepted as an access token and an
/// access token is never accepted as a context token. Claims: <c>sub</c> (user), <c>chat</c>, <c>jti</c>, <c>iat</c>, <c>exp</c>: no role,
/// no e-mail, no name. The lifetime is the configured number of seconds and never more than 120, on issue AND on validation (a token with a
/// longer life is refused even when it carries the right signature). Time comes from the injected clock.
/// </summary>
public sealed class ContextTokenService(IOptions<ToolsOptions> options, IClock clock) : IContextTokens
{
    public const string Audience = "documind-tools";
    public const string Issuer = "documind";
    public const string ChatClaim = "chat";

    /// <summary>A real token is a few hundred characters; anything far longer is not parsed at all.</summary>
    private const int MaxTokenLength = 2048;

    private static readonly JsonWebTokenHandler Handler = new();

    public ContextToken Issue(Guid userId, Guid chatId)
    {
        var settings = options.Value;
        var seconds = Math.Clamp(settings.ContextTokenSeconds, 1, ToolLimits.MaxContextTokenSeconds);
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(clock.UtcNow.ToUnixTimeSeconds()); // whole seconds, like the claims
        var expires = issuedAt.AddSeconds(seconds);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = issuedAt.UtcDateTime,
            NotBefore = issuedAt.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = Credentials(settings.ContextTokenKey),
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(ChatClaim, chatId.ToString()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            ]),
        };

        return new ContextToken(Handler.CreateToken(descriptor), expires);
    }

    public async Task<ContextTokenClaims?> ValidateAsync(string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return null;
        }

        try
        {
            var result = await Handler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Value.ContextTokenKey)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256], // never "none", never an algorithm the token chooses
                ClockSkew = TimeSpan.Zero,
                // The injected clock decides, so a test can move time and the rule is the same one everywhere.
                LifetimeValidator = (notBefore, expires, _, _) =>
                    expires is not null && clock.UtcNow.UtcDateTime < expires.Value && (notBefore is null || notBefore.Value <= clock.UtcNow.UtcDateTime),
            });

            if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
            {
                return null;
            }

            return ClaimsOf(jwt);
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException or FormatException)
        {
            return null; // anything that is not a token is simply not valid
        }
    }

    private static ContextTokenClaims? ClaimsOf(JsonWebToken jwt)
    {
        if (!jwt.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Sub, out var sub) || !Guid.TryParse(sub, out var userId) || userId == Guid.Empty ||
            !jwt.TryGetPayloadValue<string>(ChatClaim, out var chat) || !Guid.TryParse(chat, out var chatId) || chatId == Guid.Empty ||
            !jwt.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Jti, out var jti) || string.IsNullOrWhiteSpace(jti) || jti.Length > 100 ||
            !jwt.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Iat, out var iat) ||
            !jwt.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Exp, out var exp))
        {
            return null;
        }

        // The lifetime limit holds for a token with the right signature too: a long-lived token is not one of ours.
        if (exp - iat > ToolLimits.MaxContextTokenSeconds || exp <= iat)
        {
            return null;
        }

        return new ContextTokenClaims(userId, chatId, jti, DateTimeOffset.FromUnixTimeSeconds(exp));
    }

    private static SigningCredentials Credentials(string key) =>
        new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256);
}
