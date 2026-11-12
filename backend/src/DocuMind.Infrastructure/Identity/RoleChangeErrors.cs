using DocuMind.Domain.Common;
using Microsoft.AspNetCore.Identity;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// Why a role change failed. Losing an optimistic-concurrency race (the user row changed between loading it and saving it, for
/// example a login failure landing in the same few milliseconds) is a conflict the caller can simply retry, not a server fault.
/// </summary>
public static class RoleChangeErrors
{
    public static Error From(IdentityResult failed, string failureText) =>
        failed.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure))
            ? Error.Conflict("Request.Conflict", "The user was changed by another request. Please try again.")
            : Error.Failure("User.RoleChangeFailed", failureText);
}
