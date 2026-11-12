using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using DocuMind.Api.Http;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Security;

/// <summary>
/// Uploads per signed-in user per minute (spec 7). It is an endpoint filter, not the global rate-limiter middleware, because that
/// middleware runs before authentication and could only tell users apart by address; this runs after it and keys on the
/// token's <c>sub</c>. The limit is per API process, like the login gate.
/// </summary>
internal sealed class UploadRateLimiter(IOptions<RateLimitOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(user =>
        RateLimitPartition.GetFixedWindowLimiter(
            user,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, options.Value.UploadPerMinute),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    public RateLimitLease Acquire(HttpContext http) => _limiter.AttemptAcquire(KeyOf(http));

    public void Dispose() => _limiter.Dispose();

    private static string KeyOf(HttpContext http) =>
        http.User.FindFirstValue("sub") is { Length: > 0 } user
            ? "user:" + user
            : "address:" + RateLimitPolicies.ClientKey(http.Connection.RemoteIpAddress);
}

internal sealed class UploadRateLimitFilter(UploadRateLimiter limiter) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        using var lease = limiter.Acquire(context.HttpContext);
        if (lease.IsAcquired)
        {
            return await next(context);
        }

        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        return ProblemMapping.Problem(
            StatusCodes.Status429TooManyRequests, "Too many requests", "RateLimit.Exceeded", "Too many uploads. Please wait and try again.");
    }
}
