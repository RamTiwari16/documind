using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Identity;
using DocuMind.Domain.Common;

namespace DocuMind.Api.Identity;

public sealed record LoginRequest(string? Email, string? Password);

/// <summary>The response body of login and refresh. The refresh token is NOT in it: it only ever travels as an HttpOnly cookie.</summary>
public sealed record AuthResponse(string AccessToken, string TokenType, int ExpiresIn, UserProfile User);

internal sealed class AuthEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth").AllowAnonymous();

        auth.MapPost("/login", LoginAsync)
            .RequireRateLimiting(RateLimitPolicies.Login)
            .WithName("Login");

        auth.MapPost("/refresh", RefreshAsync)
            .RequireRateLimiting(RateLimitPolicies.Refresh)
            .AddEndpointFilter<SameOriginFilter>()
            .WithName("RefreshToken");

        auth.MapPost("/logout", LogoutAsync)
            .AddEndpointFilter<SameOriginFilter>()
            .WithName("Logout");

        // Authenticated (the fallback policy applies): who am I?
        app.MapGet("/api/me", MeAsync).WithName("GetMe");
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest? body,
        ICommandHandler<LoginCommand, AuthTokens> handler,
        IClock clock,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new LoginCommand(body?.Email ?? string.Empty, body?.Password ?? string.Empty), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Issue(result.Value, http, clock);
    }

    private static async Task<IResult> RefreshAsync(
        ICommandHandler<RefreshCommand, AuthTokens> handler,
        IClock clock,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new RefreshCommand(RefreshCookie.Read(http.Request)), cancellationToken);
        if (result.IsFailure)
        {
            // Only a definitively dead token (unknown, expired, revoked, reused) clears the cookie. A lost race (409) must
            // not: the winner's response carries the live cookie, and clearing it here would sign the user out.
            if (result.Error != IdentityErrors.RefreshConflict)
            {
                RefreshCookie.Delete(http.Response);
            }

            return result.Error.ToProblem();
        }

        return Issue(result.Value, http, clock);
    }

    private static async Task<IResult> LogoutAsync(
        ICommandHandler<LogoutCommand> handler,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new LogoutCommand(RefreshCookie.Read(http.Request)), cancellationToken);
        RefreshCookie.Delete(http.Response);
        return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
    }

    private static async Task<IResult> MeAsync(IQueryHandler<GetCurrentUserQuery, UserProfile> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetCurrentUserQuery(), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static IResult Issue(AuthTokens tokens, HttpContext http, IClock clock)
    {
        RefreshCookie.Append(http.Response, tokens.RefreshToken, tokens.RefreshTokenExpiresAt);
        var expiresIn = Math.Max(0, (int)(tokens.AccessToken.ExpiresAt - clock.UtcNow).TotalSeconds);
        return Results.Ok(new AuthResponse(tokens.AccessToken.Value, "Bearer", expiresIn, tokens.User));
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
