using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using DocuMind.Application.Contracts.Chats;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Application.Tools;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Tools;

/// <summary>The names the tool endpoint's authentication and its controller share.</summary>
public static class ToolContextDefaults
{
    /// <summary>The authentication scheme of the tool endpoint. It is NOT the bearer scheme: a user's access token can never open the door.</summary>
    public const string Scheme = "ToolContext";

    public const string KeyHeader = "X-Internal-Api-Key";
    public const string TokenHeader = "X-Context-Token";

    // The claims of the principal this scheme builds. They come from the database and from the validated token, never from the request.
    public const string ChatClaim = "chat";
    public const string TokenIdClaim = "jti";
    public const string ExpiresClaim = "exp";
}

/// <summary>
/// The authentication of <c>POST /internal/tools/{name}</c> (spec 4.7, 5.2, M6 plan). A call is signed in only when ALL of this holds, and
/// any failure is the same plain 401 with no hint of which part failed:
/// <list type="number">
/// <item>the internal API key is the shared secret (compared in constant time, on hashes, so neither its content nor its length leaks);</item>
/// <item>the context token is valid: right key, right audience, not expired, at most two minutes long, signed by .NET;</item>
/// <item>the user still exists, is not locked out, and the chat is the user's own.</item>
/// </list>
/// The principal it builds carries the user's role as the DATABASE says it is now, so the use-case pipeline (role declarations, validators)
/// works exactly as for a signed-in user, and a role change is in force on the very next call. It never reads an <c>Authorization</c> header.
/// </summary>
internal sealed class ToolContextAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IToolSettings settings,
    IContextTokens tokens,
    IActiveUsers users,
    IChatOwnership chats) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    // No reason is ever given to the caller (and none contains a secret): a probe learns nothing from the way it fails.
    private static readonly AuthenticateResult Refused = AuthenticateResult.Fail("The tool call is not authenticated.");

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!KeyMatches(Request.Headers[ToolContextDefaults.KeyHeader], settings.InternalApiKey))
        {
            return Refused;
        }

        var tokenHeader = Request.Headers[ToolContextDefaults.TokenHeader];
        if (tokenHeader.Count != 1)
        {
            return Refused;
        }

        var cancellationToken = Context.RequestAborted;
        var claims = await tokens.ValidateAsync(tokenHeader[0], cancellationToken);
        if (claims is null)
        {
            return Refused;
        }

        // Fresh from the database on every call: the user must still exist and not be locked, and the role is the one they have now.
        var user = await users.FindAsync(claims.UserId, cancellationToken);
        if (user is null || !await chats.OwnsAsync(claims.UserId, claims.ChatId, cancellationToken))
        {
            return Refused;
        }

        var identity = new ClaimsIdentity(
        [
            new Claim("sub", user.Id.ToString()),
            new Claim("role", RoleNames.ToName(user.Role)),
            new Claim(ToolContextDefaults.ChatClaim, claims.ChatId.ToString()),
            new Claim(ToolContextDefaults.TokenIdClaim, claims.TokenId),
            new Claim(ToolContextDefaults.ExpiresClaim, claims.ExpiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ],
        authenticationType: ToolContextDefaults.Scheme);

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), ToolContextDefaults.Scheme));
    }

    /// <summary>Equal secrets, in constant time: both sides are hashed first, so a wrong key of another length takes as long as one of the same length.</summary>
    private static bool KeyMatches(Microsoft.Extensions.Primitives.StringValues supplied, string expected)
    {
        if (supplied.Count != 1 || string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var left = SHA256.HashData(Encoding.UTF8.GetBytes(supplied[0] ?? string.Empty));
        var right = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(left, right);
    }
}

internal static class ToolContextSetup
{
    public static IServiceCollection AddToolContextAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ToolContextAuthenticationHandler>(ToolContextDefaults.Scheme, _ => { });
        return services;
    }
}
