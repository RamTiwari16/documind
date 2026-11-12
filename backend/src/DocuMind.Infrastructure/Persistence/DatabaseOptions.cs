using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Persistence;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>Apply EF Core migrations when the API starts. On for local Docker; a real deployment should migrate as a separate step.</summary>
    public bool MigrateOnStartup { get; set; }

    /// <summary>Copied from ConnectionStrings:Default. Secret: user-secrets or the environment, never a file in git.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>How long to wait for SQL Server to accept connections before giving up (it starts slower than the API).</summary>
    public int ConnectTimeoutSeconds { get; set; } = 90;
}

/// <summary>
/// Demo users come from configuration only (spec M1: passwords from .env, never hard-coded). A user whose password is not
/// configured is simply not created.
/// </summary>
public sealed class SeedOptions
{
    public const string SectionName = "Seed";

    public string? AdminPassword { get; set; }

    public string? ManagerPassword { get; set; }

    public string? ViewerPassword { get; set; }

    public bool HasAnyPassword =>
        !string.IsNullOrWhiteSpace(AdminPassword) ||
        !string.IsNullOrWhiteSpace(ManagerPassword) ||
        !string.IsNullOrWhiteSpace(ViewerPassword);
}

public sealed class DatabaseOptionsValidator : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options) =>
        string.IsNullOrWhiteSpace(options.ConnectionString)
            ? ValidateOptionsResult.Fail(
                "ConnectionStrings:Default is not configured. Set it with user-secrets or the ConnectionStrings__Default environment variable.")
            : ValidateOptionsResult.Success;
}
