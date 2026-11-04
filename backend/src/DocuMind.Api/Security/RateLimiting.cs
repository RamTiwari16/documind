using System.Globalization;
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

    // Keyed by the connection's address. Behind nginx this is only the real client when ForwardedHeaders trusts nginx's network.
    private static RateLimitPartition<string> PerClient(HttpContext context, int permitsPerMinute) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            });
}
