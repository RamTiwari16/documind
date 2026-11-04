using DocuMind.Domain.Contracts.Identity;
using Microsoft.AspNetCore.Identity;

namespace DocuMind.Infrastructure.Identity;

/// <summary>The fixed Identity rules from the spec (component 13): password policy and lock-out.</summary>
public static class IdentityPolicy
{
    public const int MaxFailedAccessAttempts = 5;

    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static void Apply(IdentityOptions options)
    {
        options.User.RequireUniqueEmail = true;

        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = false;

        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = MaxFailedAccessAttempts;
        options.Lockout.DefaultLockoutTimeSpan = LockoutDuration;
    }
}

/// <summary>Fixed ids so the three roles are seeded by the migration itself and exist in every database.</summary>
public static class RoleIds
{
    public static readonly Guid Admin = new("00000000-0000-0000-0000-0000000000a1");
    public static readonly Guid Manager = new("00000000-0000-0000-0000-0000000000a2");
    public static readonly Guid Viewer = new("00000000-0000-0000-0000-0000000000a3");

    public static Guid For(Role role) => role switch
    {
        Role.Admin => Admin,
        Role.Manager => Manager,
        Role.Viewer => Viewer,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };
}
