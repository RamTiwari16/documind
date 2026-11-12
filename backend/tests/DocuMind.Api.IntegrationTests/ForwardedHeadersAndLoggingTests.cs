using System.Net;
using DocuMind.Api.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Pretends the TCP peer is the loopback address, as nginx would be for the real API (TestServer has no peer address).</summary>
internal sealed class LoopbackPeerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            return nextMiddleware();
        });
        next(app);
    };
}

public sealed class TrustedProxyApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["ForwardedHeaders:TrustedNetworks:0"] = "127.0.0.0/8",
        ["RateLimiting:LoginPerMinute"] = "3",
    };

    protected override void ConfigureExtraServices(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, LoopbackPeerStartupFilter>());
}

/// <summary>Collects every Serilog event the app writes, so tests can inspect what really reaches the log.</summary>
public sealed class CollectingSink : ILogEventSink
{
    private readonly List<LogEvent> _events = [];

    public IReadOnlyList<LogEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public void Emit(LogEvent logEvent)
    {
        lock (_events)
        {
            _events.Add(logEvent);
        }
    }
}

public sealed class LoggingApiFactory : ApiFactory
{
    public CollectingSink Sink { get; } = new();

    protected override void ConfigureExtraServices(IServiceCollection services) =>
        services.AddSingleton<ILogEventSink>(Sink); // picked up by .ReadFrom.Services(...) in Program
}

/// <summary>
/// The carried-over M0 requirement "trust X-Forwarded-For only from the proxy", the IPv6 rate-limit grouping, and the spec 7
/// rules "a correlation id appears in every log line" and "never log passwords or unmasked PII".
/// </summary>
public class ForwardedHeadersAndLoggingTests
{
    private static async Task WithApp<T>(Func<T, Task> test)
        where T : ApiFactory, new()
    {
        var factory = new T();
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            await test(factory);
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }

    private static async Task<HttpStatusCode> LoginFrom(ApiClient client, string forwardedFor)
    {
        var response = await client.SendAsync(
            HttpMethod.Post, "/api/auth/login", new { email = "nobody@documind.test", password = "Wrong-Passw0rd-1" },
            headers: new Dictionary<string, string> { ["X-Forwarded-For"] = forwardedFor });
        return response.StatusCode;
    }

    // --- forwarded headers ----------------------------------------------------------------------------------------------

    [SqlServerFact]
    public Task From_a_trusted_proxy_the_forwarded_client_address_decides_the_rate_limit_bucket() => WithApp<TrustedProxyApiFactory>(async factory =>
    {
        var client = factory.NewClient();
        for (var i = 0; i < 3; i++)
        {
            (await LoginFrom(client, "203.0.113.1")).ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await LoginFrom(client, "203.0.113.1")).ShouldBe(HttpStatusCode.TooManyRequests); // client 1 used its three
        (await LoginFrom(client, "203.0.113.2")).ShouldBe(HttpStatusCode.Unauthorized); // client 2 has its own bucket
    });

    [SqlServerFact]
    public Task From_an_untrusted_peer_a_spoofed_forwarded_address_buys_no_extra_attempts() => WithApp<RateLimitedApiFactory>(async factory =>
    {
        var client = factory.NewClient();
        for (var i = 0; i < 3; i++)
        {
            await LoginFrom(client, $"203.0.113.{i + 1}");
        }

        // Nothing is trusted by default, so changing X-Forwarded-For must not open a new bucket.
        (await LoginFrom(client, "198.51.100.77")).ShouldBe(HttpStatusCode.TooManyRequests);
    });

    [Fact]
    public void An_ipv6_client_is_grouped_by_its_64_bit_prefix()
    {
        var a = RateLimitPolicies.ClientKey(IPAddress.Parse("2001:db8:abcd:12::1"));
        var sameSubnet = RateLimitPolicies.ClientKey(IPAddress.Parse("2001:db8:abcd:12:ffff:eeee:dddd:cccc"));
        var otherSubnet = RateLimitPolicies.ClientKey(IPAddress.Parse("2001:db8:abcd:13::1"));

        sameSubnet.ShouldBe(a);
        otherSubnet.ShouldNotBe(a);
    }

    [Fact]
    public void An_ipv4_address_an_ipv4_mapped_address_and_a_missing_address_have_stable_keys()
    {
        RateLimitPolicies.ClientKey(IPAddress.Parse("203.0.113.5")).ShouldBe("203.0.113.5");
        RateLimitPolicies.ClientKey(IPAddress.Parse("203.0.113.5").MapToIPv6()).ShouldBe("203.0.113.5");
        RateLimitPolicies.ClientKey(null).ShouldBe("unknown");
    }

    // --- logging ---------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public Task The_correlation_id_is_on_the_log_lines_of_the_request() => WithApp<LoggingApiFactory>(async factory =>
    {
        var client = factory.NewClient();

        await client.SendAsync(HttpMethod.Get, "/health", headers: new Dictionary<string, string> { ["X-Correlation-Id"] = "log-trace-123" });

        factory.Sink.Events
            .Select(e => e.Properties.GetValueOrDefault("CorrelationId")?.ToString())
            .ShouldContain("\"log-trace-123\"");
    });

    [SqlServerFact]
    public Task A_duplicate_key_race_never_writes_the_clear_email_to_the_log() => WithApp<LoggingApiFactory>(async factory =>
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var email = $"dupe-race-{Guid.NewGuid():N}@documind.test";

        // The unique-index backstop fires for the losers. SQL Server's message then contains the key value (the email), which
        // EF Core would print at Error level by default.
        var calls = Enumerable.Range(0, 8).Select(_ => client.PostAsync(
            "/api/admin/users",
            new DocuMind.Api.Identity.CreateUserRequest(email, "Race", TestSecrets.Password(), DocuMind.Domain.Contracts.Identity.Role.Viewer, "QA", "en"),
            admin));
        var statuses = (await Task.WhenAll(calls)).Select(r => r.StatusCode).ToArray();

        statuses.ShouldAllBe(s => s == HttpStatusCode.Created || s == HttpStatusCode.Conflict);
        var text = string.Join('\n', factory.Sink.Events.Select(e =>
            e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture) + " " + e.Exception));
        text.ShouldNotContain(email, Case.Insensitive);
        text.ShouldNotContain("duplicate key value", Case.Insensitive);
    });

    [SqlServerFact]
    public Task Logs_never_contain_a_password_a_clear_email_a_token_or_a_refresh_cookie() => WithApp<LoggingApiFactory>(async factory =>
    {
        var client = factory.NewClient();
        var marker = Guid.NewGuid().ToString("N")[..10];
        var wrong = $"Wr0ng-{marker}-Passw0rd";
        var email = $"logcheck.{marker}@documind.test";

        await client.LoginAsync(email, wrong);
        var login = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        await client.RefreshAsync(login.RefreshCookie);
        await client.GetAsync("/api/me", login.AccessToken);
        await client.GetAsync("/api/me", "not.a.jwt");

        var text = string.Join('\n', factory.Sink.Events.Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture) + " " + string.Join(' ', e.Properties.Select(p => $"{p.Key}={p.Value}"))));
        text.ShouldNotBeNullOrWhiteSpace();
        text.ShouldNotContain(wrong);
        text.ShouldNotContain(email);
        text.ShouldNotContain($"logcheck.{marker}");
        text.ShouldNotContain(factory.ViewerPassword);
        text.ShouldNotContain(login.AccessToken);
        text.ShouldNotContain(login.RefreshCookie!);
        text.ShouldNotContain(factory.JwtSigningKey);
        text.ShouldNotContain(factory.AdminPassword);
    });
}
