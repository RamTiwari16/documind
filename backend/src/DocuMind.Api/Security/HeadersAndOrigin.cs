using DocuMind.Api.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Security;

public sealed class SecurityOptions
{
    public const string SectionName = "Cors";

    /// <summary>Browser origins allowed to call the API with credentials (the Angular app). Empty means none.</summary>
    public string[] AllowedOrigins { get; set; } = [];
}

public sealed class SecurityOptionsValidator : IValidateOptions<SecurityOptions>
{
    public ValidateOptionsResult Validate(string? name, SecurityOptions options)
    {
        var bad = options.AllowedOrigins
            .Where(o => !Uri.TryCreate(o, UriKind.Absolute, out var uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                        o.Contains('*', StringComparison.Ordinal) ||
                        uri.PathAndQuery != "/" ||
                        o.EndsWith('/'))
            .ToArray();

        return bad.Length == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Cors:AllowedOrigins must be plain http(s) origins such as http://localhost:4200 (no wildcard, path or trailing slash).");
    }
}

/// <summary>
/// Headers every API response carries (carried over from the M0 security review: the API is published on 127.0.0.1:5080
/// without nginx in front, so it sets its own). Responses are JSON, never framed and never cached.
/// </summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
            headers["X-Frame-Options"] = "DENY";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), interest-cohort=()";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";

            // Everything under /api is user-specific (tokens, folders, audit): no shared or browser cache may keep it.
            if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                headers.CacheControl = "no-store";
                headers.Pragma = "no-cache";
            }

            return Task.CompletedTask;
        });

        return next(context);
    }
}

/// <summary>
/// Endpoints that act on the refresh COOKIE (refresh, logout) refuse a browser request from a foreign origin. SameSite=Strict
/// already keeps the cookie off cross-site requests; this is the second layer (ADR-002). Requests without an Origin header
/// (curl, server-to-server, tests) carry no ambient cookie and are not affected.
/// </summary>
internal sealed class SameOriginFilter(IOptions<SecurityOptions> options) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        var origin = request.Headers.Origin.ToString();

        if (origin.Length > 0 && !IsAllowed(origin, request))
        {
            context.Result = ProblemMapping.Problem(
                StatusCodes.Status403Forbidden, "Forbidden", "Auth.ForeignOrigin", "This request is not allowed from that origin.")
                .AsActionResult();
            return;
        }

        await next();
    }

    private bool IsAllowed(string origin, HttpRequest request) =>
        options.Value.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase) ||
        string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
}
