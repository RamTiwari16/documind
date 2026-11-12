using DocuMind.Domain.Common;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Losing an optimistic-concurrency race during a role change is a retryable conflict (409), not a server fault.</summary>
public class RoleChangeErrorsTests
{
    [Fact]
    public void A_lost_concurrency_race_is_a_conflict_the_caller_can_retry()
    {
        var failed = IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());

        var error = RoleChangeErrors.From(failed, "The sessions could not be ended.");

        error.Type.ShouldBe(ErrorType.Conflict);
        error.Code.ShouldBe("Request.Conflict");
    }

    [Fact]
    public void Any_other_failure_keeps_its_own_code_and_text()
    {
        var failed = IdentityResult.Failed(new IdentityErrorDescriber().DefaultError());

        var error = RoleChangeErrors.From(failed, "The role could not be changed.");

        error.Type.ShouldBe(ErrorType.Failure);
        error.Code.ShouldBe("User.RoleChangeFailed");
        error.Description.ShouldBe("The role could not be changed.");
    }
}
