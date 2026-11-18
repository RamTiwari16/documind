using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Identity;
using DocuMind.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;

namespace DocuMind.Api.Identity;

public sealed record LoginRequest(string? Email, string? Password);

/// <summary>The response body of login and refresh. The refresh token is NOT in it: it only ever travels as an HttpOnly cookie.</summary>
public sealed record AuthResponse(string AccessToken, string TokenType, int ExpiresIn, UserProfile User);

[Route("api")]
public sealed class AuthController : ApiControllerBase
{
    [HttpPost("auth/login", Name = "Login")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<IActionResult> LoginAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] LoginRequest? body,
        [FromServices] ICommandHandler<LoginCommand, AuthTokens> handler,
        [FromServices] IClock clock,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new LoginCommand(body?.Email ?? string.Empty, body?.Password ?? string.Empty), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Issue(result.Value, clock);
    }

    [HttpPost("auth/refresh", Name = "RefreshToken")]
    [ProducesResponseType<AuthResponse>(StatusCodes.Status200OK)]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Refresh)]
    [ServiceFilter(typeof(SameOriginFilter))]
    public async Task<IActionResult> RefreshAsync(
        [FromServices] ICommandHandler<RefreshCommand, AuthTokens> handler,
        [FromServices] IClock clock,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new RefreshCommand(RefreshCookie.Read(Request)), cancellationToken);
        if (result.IsFailure)
        {
            // Only a definitively dead token (unknown, expired, revoked, reused) clears the cookie. A lost race (409) must
            // not: the winner's response carries the live cookie, and clearing it here would sign the user out.
            if (result.Error != IdentityErrors.RefreshConflict)
            {
                RefreshCookie.Delete(Response);
            }

            return ProblemFor(result.Error);
        }

        return Issue(result.Value, clock);
    }

    [HttpPost("auth/logout", Name = "Logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [AllowAnonymous]
    [ServiceFilter(typeof(SameOriginFilter))]
    public async Task<IActionResult> LogoutAsync(
        [FromServices] ICommandHandler<LogoutCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new LogoutCommand(RefreshCookie.Read(Request)), cancellationToken);
        RefreshCookie.Delete(Response);
        return result.IsFailure ? ProblemFor(result.Error) : NoContent();
    }

    /// <summary>Authenticated (the fallback policy applies): who am I?</summary>
    [HttpGet("me", Name = "GetMe")]
    [ProducesResponseType<UserProfile>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MeAsync(
        [FromServices] IQueryHandler<GetCurrentUserQuery, UserProfile> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetCurrentUserQuery(), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    private OkObjectResult Issue(AuthTokens tokens, IClock clock)
    {
        RefreshCookie.Append(Response, tokens.RefreshToken, tokens.RefreshTokenExpiresAt);
        var expiresIn = Math.Max(0, (int)(tokens.AccessToken.ExpiresAt - clock.UtcNow).TotalSeconds);
        return Ok(new AuthResponse(tokens.AccessToken.Value, "Bearer", expiresIn, tokens.User));
    }
}

/// <summary>The refresh token cookie: HttpOnly (script cannot read it), Secure, SameSite=Strict, and only sent to /api/auth.</summary>
internal static class RefreshCookie
{
    public const string Name = "documind_refresh";
    public const string CookiePath = "/api/auth";

    public static string? Read(HttpRequest request) => request.Cookies[Name];

    public static void Append(HttpResponse response, string value, DateTimeOffset expires) =>
        response.Cookies.Append(Name, value, Options(expires));

    public static void Delete(HttpResponse response) => response.Cookies.Delete(Name, Options(null));

    private static CookieOptions Options(DateTimeOffset? expires) =>
        new()
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = CookiePath,
            Expires = expires,
            IsEssential = true,
        };
}
