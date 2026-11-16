using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using DocuMind.Api.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Security;

/// <summary>
/// Requests per signed-in user per minute, and requests in flight per user (spec 7). It is used as an MVC resource filter, not as
/// the global rate-limiter middleware, because that middleware runs before authentication and could only tell users apart by
/// address; a filter runs after it and keys on the token's <c>sub</c>. The limits are per API process, like the login gate.
/// One class holds the mechanics; <see cref="UploadRateLimiter"/> and <see cref="ChatRateLimiter"/> only say which numbers apply.
/// </summary>
internal abstract class PerUserRateLimiter(int permitsPerMinute, int concurrentPerUser, int? concurrentTotal) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(user =>
        RateLimitPartition.GetFixedWindowLimiter(
            user,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, permitsPerMinute),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // How many requests are in flight, per user and (optionally) in all. A lease is held for the whole request, body and streamed
    // response included.
    private readonly PartitionedRateLimiter<string> _concurrentPerUser = PartitionedRateLimiter.Create<string, string>(user =>
        RateLimitPartition.GetConcurrencyLimiter(
            user,
            _ => new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, concurrentPerUser), QueueLimit = 0 }));

    private readonly ConcurrencyLimiter? _concurrentTotal = concurrentTotal is { } total
        ? new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, total), QueueLimit = 0 })
        : null;

    public RateLimitLease Acquire(HttpContext http) => _limiter.AttemptAcquire(KeyOf(http));

    /// <summary>A lease for one request in flight, or a failed lease when this user (or everybody) has too many already.</summary>
    public RateLimitLease AcquireConcurrent(HttpContext http)
    {
        var perUser = _concurrentPerUser.AttemptAcquire(KeyOf(http));
        if (!perUser.IsAcquired || _concurrentTotal is null)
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
        _concurrentTotal?.Dispose();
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

/// <summary>Uploads per signed-in user per minute, and uploads in flight per user and in all.</summary>
internal sealed class UploadRateLimiter(IOptions<RateLimitOptions> options)
    : PerUserRateLimiter(options.Value.UploadPerMinute, options.Value.UploadConcurrentPerUser, options.Value.UploadConcurrentTotal);

/// <summary>Chat messages per signed-in user per minute, and answers streaming to one user at once.</summary>
internal sealed class ChatRateLimiter(IOptions<RateLimitOptions> options)
    : PerUserRateLimiter(options.Value.ChatPerMinute, options.Value.ChatConcurrentPerUser, concurrentTotal: null);

/// <summary>
/// The per-user limits as an MVC resource filter, so it runs before model binding and for the whole request (the lease is held
/// until the response has been written, which for a streamed answer is the end of the stream). Applied with
/// <c>[ServiceFilter]</c> and an Order below the folder-access attribute's 0: the cheap per-user limit first, then the work.
/// </summary>
internal abstract class PerUserRateLimitFilter(PerUserRateLimiter limiter, string detail) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        // In flight first: a request turned away because the user already has one running must not also use up one of their
        // per-minute permits (the lease is held until the request ends, so this is what bounds requests in flight, however
        // slowly they arrive or stream). A request turned away here is cheap (one 429 after authentication), so it is not metered
        // against the per-minute allowance either.
        using var inFlight = limiter.AcquireConcurrent(context.HttpContext);
        if (!inFlight.IsAcquired)
        {
            context.Result = TooMany(detail);
            return;
        }

        using var lease = limiter.Acquire(context.HttpContext);
        if (lease.IsAcquired)
        {
            await next();
            return;
        }

        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        context.Result = TooMany(detail);
    }

    private static IActionResult TooMany(string detail) =>
        ProblemMapping.Problem(StatusCodes.Status429TooManyRequests, "Too many requests", "RateLimit.Exceeded", detail).AsActionResult();
}

internal sealed class UploadRateLimitFilter(UploadRateLimiter limiter)
    : PerUserRateLimitFilter(limiter, "Too many uploads. Please wait and try again.");

internal sealed class ChatRateLimitFilter(ChatRateLimiter limiter)
    : PerUserRateLimitFilter(limiter, "Too many chat messages. Please wait and try again.");
