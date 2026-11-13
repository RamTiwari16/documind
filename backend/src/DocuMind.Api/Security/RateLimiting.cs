using System.Globalization;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using DocuMind.Api.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Security;

public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Login attempts per client address per minute (account lock-out is a second, per-account limit).</summary>
    public int LoginPerMinute { get; set; } = 10;

    public int RefreshPerMinute { get; set; } = 30;

    /// <summary>Uploads per signed-in user per minute.</summary>
    public int UploadPerMinute { get; set; } = 20;

    /// <summary>
    /// Uploads one user may have in flight at once. The per-minute limit only counts starts, and a slow body can be held open
    /// for a long time while the whole form is buffered to disk, so it does not bound the disk and connections used.
    /// </summary>
    public int UploadConcurrentPerUser { get; set; } = 3;

    /// <summary>Uploads in flight at once across all users.</summary>
    public int UploadConcurrentTotal { get; set; } = 16;

    /// <summary>Chat messages per signed-in user per minute (spec 7).</summary>
    public int ChatPerMinute { get; set; } = 20;

    /// <summary>
    /// Answers streaming to one user at once. A stream holds a request, an upstream call and a database scope open for as long as the
    /// answer takes, and the per-minute limit only counts starts.
    /// </summary>
    public int ChatConcurrentPerUser { get; set; } = 2;
}

internal static class RateLimitPolicies
{
    public const string Login = "login";
    public const string Refresh = "refresh";

    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services)
    {
        services.AddOptions<RateLimitOptions>().BindConfiguration(RateLimitOptions.SectionName);

        // Configured through the options pipeline so the limits are read from configuration when first needed.
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<RateLimitOptions>>((options, configured) =>
        {
            var limits = configured.Value;
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(Login, context => PerClient(context, limits.LoginPerMinute));
            options.AddPolicy(Refresh, context => PerClient(context, limits.RefreshPerMinute));

            options.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                var result = ProblemMapping.Problem(
                    StatusCodes.Status429TooManyRequests, "Too many requests", "RateLimit.Exceeded", "Too many requests. Please wait and try again.");
                await result.ExecuteAsync(context.HttpContext);
            };
        });

        services.AddRateLimiter(static _ => { });
        return services;
    }

    // Keyed by the connection's address. Behind nginx this is only the real client when ForwardedHeaders trusts nginx's network
    // (and nginx itself sees the real client: see ADR-004). IPv6 clients are grouped by /64, because one subscriber normally
    // controls a whole /64 and could otherwise mint a fresh bucket per request.
    private static RateLimitPartition<string> PerClient(HttpContext context, int permitsPerMinute) =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientKey(context.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            });

    internal static string ClientKey(System.Net.IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        return Convert.ToHexString(bytes[..8]) + "/64";
    }
}
