using System.Security.Claims;
using DocuMind.Api.Http;
using DocuMind.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// The upload rate limit counts starts per minute; this bounds uploads in flight, per user and in all (security review F5 of M2):
/// a slow body is buffered to disk for as long as it trickles in.
/// </summary>
public class UploadConcurrencyTests
{
    private static UploadRateLimiter Limiter(int perUser, int total) =>
        new(Options.Create(new RateLimitOptions { UploadPerMinute = 1000, UploadConcurrentPerUser = perUser, UploadConcurrentTotal = total }));

    private static DefaultHttpContext As(string user) =>
        new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], "test")) };

    [Fact]
    public void A_user_cannot_have_more_uploads_in_flight_than_the_limit()
    {
        using var limiter = Limiter(perUser: 2, total: 100);
        var http = As("ann");

        using var first = limiter.AcquireConcurrent(http);
        using var second = limiter.AcquireConcurrent(http);
        using var third = limiter.AcquireConcurrent(http);

        first.IsAcquired.ShouldBeTrue();
        second.IsAcquired.ShouldBeTrue();
        third.IsAcquired.ShouldBeFalse();
    }

    [Fact]
    public void Finishing_an_upload_frees_its_place()
    {
        using var limiter = Limiter(perUser: 1, total: 100);
        var http = As("ann");

        var first = limiter.AcquireConcurrent(http);
        limiter.AcquireConcurrent(http).IsAcquired.ShouldBeFalse();
        first.Dispose();

        using var again = limiter.AcquireConcurrent(http);
        again.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public void One_users_uploads_do_not_use_up_another_users_place()
    {
        using var limiter = Limiter(perUser: 1, total: 100);

        using var ann = limiter.AcquireConcurrent(As("ann"));
        using var bob = limiter.AcquireConcurrent(As("bob"));

        ann.IsAcquired.ShouldBeTrue();
        bob.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public void Everybody_together_cannot_exceed_the_total_and_a_refused_upload_keeps_no_place()
    {
        using var limiter = Limiter(perUser: 2, total: 2);
        using var ann = limiter.AcquireConcurrent(As("ann"));
        using var bob = limiter.AcquireConcurrent(As("bob"));

        // Refused three times for the total (more than the two places a user has): each refusal must hand back the per-user place it briefly took.
        for (var i = 0; i < 3; i++)
        {
            using var refused = limiter.AcquireConcurrent(As("cat"));
            refused.IsAcquired.ShouldBeFalse();
        }

        ann.Dispose();
        using var cat = limiter.AcquireConcurrent(As("cat"));
        cat.IsAcquired.ShouldBeTrue();
    }

    [Fact]
    public void A_user_with_no_token_is_limited_by_address()
    {
        using var limiter = Limiter(perUser: 1, total: 100);
        var anonymous = new DefaultHttpContext();

        using var first = limiter.AcquireConcurrent(anonymous);
        using var second = limiter.AcquireConcurrent(anonymous);

        first.IsAcquired.ShouldBeTrue();
        second.IsAcquired.ShouldBeFalse();
    }

    private static ResourceExecutingContext ContextFor(HttpContext http) =>
        new(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []);

    /// <summary>Stands in for the rest of the pipeline. <paramref name="ran"/> is set when the filter let the request through.</summary>
    private static ResourceExecutionDelegate Pipeline(HttpContext http, Action ran, Task? hold = null) => async () =>
    {
        ran();
        if (hold is not null)
        {
            await hold;
        }

        return new ResourceExecutedContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
    };

    private static int? RefusedWith(ResourceExecutingContext context) =>
        context.Result is ResultActionResult { Result: IStatusCodeHttpResult refused } ? refused.StatusCode : null;

    [Fact]
    public async Task The_resource_filter_refuses_an_upload_while_the_users_limit_is_in_use_and_admits_the_next_one_afterwards()
    {
        using var limiter = Limiter(perUser: 1, total: 100);
        var filter = new UploadRateLimitFilter(limiter);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        var ann = As("ann");
        var first = ContextFor(ann);
        var firstTask = filter.OnResourceExecutionAsync(first, Pipeline(ann, started.SetResult, release.Task));
        await started.Task; // the first upload is now "in flight": its body is still arriving

        var secondRan = false;
        var second = ContextFor(As("ann"));
        await filter.OnResourceExecutionAsync(second, Pipeline(ann, () => secondRan = true));

        var bobRan = false;
        var other = ContextFor(As("bob"));
        await filter.OnResourceExecutionAsync(other, Pipeline(ann, () => bobRan = true));

        release.SetResult();
        await firstTask;

        var thirdRan = false;
        var third = ContextFor(As("ann"));
        await filter.OnResourceExecutionAsync(third, Pipeline(ann, () => thirdRan = true));

        secondRan.ShouldBeFalse();
        RefusedWith(second).ShouldBe(StatusCodes.Status429TooManyRequests);
        bobRan.ShouldBeTrue();
        other.Result.ShouldBeNull();
        first.Result.ShouldBeNull();
        thirdRan.ShouldBeTrue();
        third.Result.ShouldBeNull();
    }
}
