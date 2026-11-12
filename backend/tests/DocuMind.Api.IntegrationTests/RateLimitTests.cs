namespace DocuMind.Api.IntegrationTests;

public sealed class RateLimitedApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["RateLimiting:LoginPerMinute"] = "3",
        ["RateLimiting:RefreshPerMinute"] = "2",
    };
}

/// <summary>
/// Acceptance criterion A10: login and refresh are rate limited with 429 + Retry-After. Every test builds its OWN app, because
/// the limiter counts per client address per minute and tests share an address: a shared app would let one test eat another's permits.
/// </summary>
public class LoginRateLimitTests
{
    private static async Task WithFreshApp(Func<RateLimitedApiFactory, Task> test)
    {
        var factory = new RateLimitedApiFactory();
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

    [SqlServerFact]
    public Task The_fourth_login_attempt_in_a_minute_is_a_429_with_retry_after_and_problem_details() => WithFreshApp(async factory =>
    {
        var client = factory.NewClient();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            (await client.LoginAsync(ApiFactory.ViewerEmail, "Wrong-Passw0rd-" + attempt)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var limited = await client.LoginAsync(ApiFactory.ViewerEmail, "Wrong-Passw0rd-4");

        limited.Response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Response.Headers.RetryAfter.ShouldNotBeNull();
        limited.Response.Headers.RetryAfter.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 60);
        limited.Response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await ApiClient.ReadJsonAsync(limited.Response)).GetProperty("code").GetString().ShouldBe("RateLimit.Exceeded");
    });

    [SqlServerFact]
    public Task Once_limited_even_the_correct_password_is_refused_until_the_window_passes() => WithFreshApp(async factory =>
    {
        var client = factory.NewClient();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await client.LoginAsync("nobody@documind.test", "Wrong-Passw0rd-" + attempt);
        }

        var correct = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

        correct.Response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        correct.RefreshCookie.ShouldBeNull();
    });

    [SqlServerFact]
    public Task Refresh_is_limited_separately_from_login() => WithFreshApp(async factory =>
    {
        var client = factory.NewClient();

        var first = await client.RefreshAsync(null);
        var second = await client.RefreshAsync(null);
        var third = await client.RefreshAsync(null);

        first.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        second.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        third.Response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    });

    [SqlServerFact]
    public Task Other_endpoints_are_not_affected_by_the_login_limit() => WithFreshApp(async factory =>
    {
        var client = factory.NewClient();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await client.LoginAsync("nobody@documind.test", "Wrong-Passw0rd-" + attempt);
        }

        (await client.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
    });
}
