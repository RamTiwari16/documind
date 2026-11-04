using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.Abstractions.Security;

/// <summary>
/// Marks a command or query that any signed-in user may run. Enforced for every handler by the pipeline decorators,
/// so a use case cannot be reached unauthenticated even if an endpoint forgets its policy (defence in depth).
/// Requests without either attribute are anonymous on purpose (login, refresh, logout).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class RequiresAuthenticationAttribute : Attribute;

/// <summary>Marks a command or query that only the listed roles may run.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class RequiresRoleAttribute(params Role[] roles) : Attribute
{
    public IReadOnlyCollection<Role> Roles { get; } = roles;
}
