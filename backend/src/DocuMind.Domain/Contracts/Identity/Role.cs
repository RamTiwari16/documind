namespace DocuMind.Domain.Contracts.Identity;

/// <summary>
/// The three roles of the product. Shared by several modules, so it lives in the Domain "contracts" namespace
/// that modules are allowed to reference (see the module-boundary architecture test).
/// There is deliberately no zero value: <c>default(Role)</c> must never be a real role.
/// </summary>
public enum Role
{
    Viewer = 1,
    Manager = 2,
    Admin = 3,
}

public static class RoleNames
{
    public const string Admin = "Admin";
    public const string Manager = "Manager";
    public const string Viewer = "Viewer";

    public static string ToName(Role role) => role switch
    {
        Role.Admin => Admin,
        Role.Manager => Manager,
        Role.Viewer => Viewer,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };

    /// <summary>Strict parse: exact names only (any casing). Numbers, padding and lists are rejected.</summary>
    public static bool TryParse(string? value, out Role role)
    {
        role = default;
        if (value is null)
        {
            return false;
        }

        foreach (var candidate in Enum.GetValues<Role>())
        {
            if (string.Equals(value, ToName(candidate), StringComparison.OrdinalIgnoreCase))
            {
                role = candidate;
                return true;
            }
        }

        return false;
    }
}
