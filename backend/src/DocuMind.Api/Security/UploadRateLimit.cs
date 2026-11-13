using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using DocuMind.Api.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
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

    // How many uploads are in flight, per user and in all. A lease is held for the whole request, form buffering included.
    private readonly PartitionedRateLimiter<string> _concurrentPerUser = PartitionedRateLimiter.Create<string, string>(user =>
        RateLimitPartition.GetConcurrencyLimiter(
            user,
            _ => new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, options.Value.UploadConcurrentPerUser), QueueLimit = 0 }));

    private readonly ConcurrencyLimiter _concurrentTotal = new(
        new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, options.Value.UploadConcurrentTotal), QueueLimit = 0 });

    public RateLimitLease Acquire(HttpContext http) => _limiter.AttemptAcquire(KeyOf(http));

    /// <summary>A lease for one upload in flight, or a failed lease when this user (or everybody) has too many already.</summary>
    public RateLimitLease AcquireConcurrent(HttpContext http)
    {
        var perUser = _concurrentPerUser.AttemptAcquire(KeyOf(http));
        if (!perUser.IsAcquired)
        {
            return perUser;
        }

        var total = _concurrentTotal.AttemptAcquire();
        if (total.IsAcquired)
        {
            return new BothLeases(perUser, total);
        }

        perUser.Dispose();
        return total;
    }

    public void Dispose()
    {
        _limiter.Dispose();
        _concurrentPerUser.Dispose();
        _concurrentTotal.Dispose();
    }

    private sealed class BothLeases(RateLimitLease perUser, RateLimitLease total) : RateLimitLease
    {
        public override bool IsAcquired => true;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                total.Dispose();
                perUser.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static string KeyOf(HttpContext http) =>
        http.User.FindFirstValue("sub") is { Length: > 0 } user
            ? "user:" + user
            : "address:" + RateLimitPolicies.ClientKey(http.Connection.RemoteIpAddress);
}

/// <summary>
/// The upload limits as an MVC resource filter, so it runs before model binding and for the whole request (the lease is held
/// until the response is written). Applied with <c>[ServiceFilter]</c> and an Order below the folder-access attribute's 0: the cheap
/// per-user limit first, then folder access (a database read).
/// </summary>
internal sealed class UploadRateLimitFilter(UploadRateLimiter limiter) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        using var lease = limiter.Acquire(context.HttpContext);
        if (lease.IsAcquired)
        {
            // Held until the request ends: this is what bounds uploads in flight, however slowly their bodies arrive.
            using var inFlight = limiter.AcquireConcurrent(context.HttpContext);
            if (inFlight.IsAcquired)
            {
                await next();
            }
            else
            {
                context.Result = TooManyUploads;
            }

            return;
        }

        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        context.Result = TooManyUploads;
    }

    private static IActionResult TooManyUploads =>
        ProblemMapping.Problem(
            StatusCodes.Status429TooManyRequests, "Too many requests", "RateLimit.Exceeded", "Too many uploads. Please wait and try again.")
            .AsActionResult();
}
