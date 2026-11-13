using System.Security.Claims;
using DocuMind.Api.Security;
using Microsoft.AspNetCore.Http;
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

    [Fact]
    public async Task The_endpoint_filter_refuses_an_upload_while_the_users_limit_is_in_use_and_admits_the_next_one_afterwards()
    {
        using var limiter = Limiter(perUser: 1, total: 100);
        var filter = new UploadRateLimitFilter(limiter);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        EndpointFilterDelegate slowUpload = async _ =>
        {
            started.SetResult();
            await release.Task;
            return "stored";
        };
        EndpointFilterDelegate quickUpload = _ => ValueTask.FromResult<object?>("stored");

        var first = filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(As("ann")), slowUpload).AsTask();
        await started.Task; // the first upload is now "in flight": its body is still arriving

        var second = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(As("ann")), quickUpload);
        var other = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(As("bob")), quickUpload);
        release.SetResult();
        var firstResult = await first;
        var third = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(As("ann")), quickUpload);

        second.ShouldBeAssignableTo<IStatusCodeHttpResult>()!.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        other.ShouldBe("stored");
        firstResult.ShouldBe("stored");
        third.ShouldBe("stored");
    }
}
