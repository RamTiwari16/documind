using System.Reflection;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Common;
using FluentValidation;
using FluentValidation.Results;

namespace DocuMind.Application.Abstractions.Pipeline;

/// <summary>
/// The checks that run before ANY handler: who may call it (attributes on the request type), then whether the input
/// is valid (FluentValidation). Doing this around every handler, instead of in each endpoint, means no use case can
/// be reached by a caller who skipped the endpoint-level policy, and no handler sees unvalidated input.
/// </summary>
internal static class RequestGuard
{
    public static async Task<Error?> CheckAsync<TRequest>(
        TRequest request,
        ICurrentUser user,
        IEnumerable<IValidator<TRequest>> validators,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var authorizationError = Authorize(typeof(TRequest), user);
        if (authorizationError is not null)
        {
            return authorizationError;
        }

        var failures = new List<ValidationFailure>();
        foreach (var validator in validators)
        {
            var result = await validator.ValidateAsync(request, cancellationToken);
            failures.AddRange(result.Errors);
        }

        if (failures.Count == 0)
        {
            return null;
        }

        var fieldErrors = failures
            .GroupBy(f => f.PropertyName)
            .ToDictionary(g => g.Key, g => g.Select(f => f.ErrorMessage).Distinct().ToArray());

        return Error.Validation("Validation.Failed", "One or more validation errors occurred.", fieldErrors);
    }

    private static Error? Authorize(Type requestType, ICurrentUser user)
    {
        var roleRequirement = requestType.GetCustomAttribute<RequiresRoleAttribute>(inherit: false);
        var authenticationRequirement = requestType.GetCustomAttribute<RequiresAuthenticationAttribute>(inherit: false);

        if (roleRequirement is null && authenticationRequirement is null)
        {
            return null; // anonymous by design (login, refresh, logout)
        }

        if (!user.IsAuthenticated || user.UserId is null || user.Role is null)
        {
            return CommonErrors.NotSignedIn;
        }

        // An empty role list matches nobody: a mistake fails closed.
        return roleRequirement is null || roleRequirement.Roles.Contains(user.Role.Value) ? null : CommonErrors.Forbidden;
    }
}
