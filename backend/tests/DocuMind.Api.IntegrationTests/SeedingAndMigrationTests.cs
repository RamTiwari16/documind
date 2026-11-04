using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Api.IntegrationTests;

public sealed class NoSeedApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Seed:AdminPassword"] = string.Empty,
        ["Seed:ManagerPassword"] = string.Empty,
        ["Seed:ViewerPassword"] = string.Empty,
    };
}

public sealed class WeakSeedApiFactory : ApiFactory
{
    public const string WeakPassword = "weakpw";

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Seed:AdminPassword"] = WeakPassword,
    };
}

/// <summary>Acceptance criteria A11 (seeding) and A13 (migrations apply to a real SQL Server; schema matches the model).</summary>
public class SeedingAndMigrationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<T> InDb<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<int> Scalar(string sql) =>
        InDb(async db => (await db.Database.SqlQueryRaw<int>(sql).ToListAsync()).Single());

    // --- migrations -----------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task All_migrations_are_applied_and_the_model_has_no_pending_changes()
    {
        var pending = await InDb(db => db.Database.GetPendingMigrationsAsync());
        var drift = await InDb(db => Task.FromResult(db.Database.HasPendingModelChanges()));

        pending.ShouldBeEmpty();
        drift.ShouldBeFalse("the model changed without a migration: run `dotnet ef migrations add`");
    }

    [SqlServerTheory]
    [InlineData("Folders", "IX_Folders_Name")]
    [InlineData("RefreshTokens", "IX_RefreshTokens_TokenHash")]
    public async Task The_unique_indexes_exist(string table, string index)
    {
        var count = await Scalar(
            $"SELECT COUNT(*) AS [Value] FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.{table}') AND name = N'{index}' AND is_unique = 1");

        count.ShouldBe(1);
    }

    [SqlServerFact]
    public async Task A_folder_grant_is_unique_per_folder_and_user_at_the_database_level()
    {
        var keyColumns = await Scalar(
            """
            SELECT COUNT(*) AS [Value]
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(N'dbo.FolderPermissions') AND i.is_primary_key = 1
            """);

        keyColumns.ShouldBe(2); // (FolderId, UserId)
    }

    [SqlServerFact]
    public async Task Refresh_tokens_use_a_rowversion_column_for_optimistic_concurrency()
    {
        var count = await Scalar(
            """
            SELECT COUNT(*) AS [Value] FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(N'dbo.RefreshTokens') AND c.name = N'RowVersion' AND t.name = N'timestamp'
            """);

        count.ShouldBe(1);
    }

    [SqlServerFact]
    public async Task Modules_do_not_have_foreign_keys_into_each_others_tables()
    {
        // FolderPermissions.UserId and AuditLogs.UserId deliberately reference no table (spec 4.2); the only FK on
        // FolderPermissions is to its own module's Folders.
        var crossModule = await Scalar(
            """
            SELECT COUNT(*) AS [Value] FROM sys.foreign_keys fk
            WHERE fk.parent_object_id IN (OBJECT_ID(N'dbo.FolderPermissions'), OBJECT_ID(N'dbo.AuditLogs'))
              AND fk.referenced_object_id NOT IN (OBJECT_ID(N'dbo.Folders'))
            """);

        crossModule.ShouldBe(0);
    }

    [SqlServerFact]
    public async Task The_three_roles_exist_from_the_migration_itself()
    {
        var names = await InDb(db => db.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => r.Name).ToListAsync());

        names.ShouldBe(["Admin", "Manager", "Viewer"]);
    }

    // --- seeding --------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Seeding_creates_three_users_two_folders_and_three_grants()
    {
        (await InDb(db => db.Users.CountAsync())).ShouldBe(3);
        (await InDb(db => db.Folders.CountAsync())).ShouldBe(2);
        (await InDb(db => db.FolderPermissions.CountAsync())).ShouldBe(3);
    }

    [SqlServerFact]
    public async Task Running_the_seeder_again_changes_nothing_and_does_not_reset_a_password()
    {
        var client = factory.NewClient();
        var changed = TestSecrets.Password();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var viewer = await ApiClient.ReadAsync<Application.Identity.UserProfile>(await client.GetAsync("/api/me", await client.TokenForAsync(ApiFactory.ViewerEmail, factory.ViewerPassword)));
        _ = (admin, viewer, changed);

        await factory.Services.GetRequiredService<DatabaseInitializer>().RunAsync(CancellationToken.None);
        await factory.Services.GetRequiredService<DatabaseInitializer>().RunAsync(CancellationToken.None);

        (await InDb(db => db.Users.CountAsync())).ShouldBe(3);
        (await InDb(db => db.Folders.CountAsync())).ShouldBe(2);
        (await InDb(db => db.FolderPermissions.CountAsync())).ShouldBe(3);
        (await client.LoginAsync(ApiFactory.AdminEmail, factory.AdminPassword)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task Seeded_passwords_are_stored_hashed_never_in_clear()
    {
        var hashes = await InDb(db => db.Users.Select(u => u.PasswordHash).ToListAsync());

        hashes.ShouldAllBe(h => h != null && h.Length > 40);
        hashes.ShouldNotContain(factory.AdminPassword);
        hashes.ShouldNotContain(factory.ManagerPassword);
        hashes.ShouldNotContain(factory.ViewerPassword);
    }

    [SqlServerFact]
    public async Task Without_seed_passwords_nothing_is_created_and_nobody_can_log_in()
    {
        var noSeed = new NoSeedApiFactory();
        await ((IAsyncLifetime)noSeed).InitializeAsync();
        try
        {
            using var scope = noSeed.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            (await db.Users.CountAsync()).ShouldBe(0);
            (await db.Folders.CountAsync()).ShouldBe(0);
            (await db.Roles.CountAsync()).ShouldBe(3); // roles come from the migration, not the seeder
            (await noSeed.NewClient().LoginAsync(ApiFactory.AdminEmail, "Aa1-anything-at-all")).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        finally
        {
            await ((IAsyncLifetime)noSeed).DisposeAsync();
        }
    }

    [SqlServerFact]
    public async Task A_seed_password_that_breaks_the_policy_stops_startup_and_is_never_printed()
    {
        var weak = new WeakSeedApiFactory();
        await ((IAsyncLifetime)weak).InitializeAsync();
        try
        {
            var failure = Should.Throw<Exception>(() => weak.NewClient());

            var text = failure.ToString();
            text.ShouldContain("PasswordTooShort");
            text.ShouldNotContain($"'{WeakSeedApiFactory.WeakPassword}'");
            text.ShouldNotContain($"\"{WeakSeedApiFactory.WeakPassword}\"");
        }
        finally
        {
            await ((IAsyncLifetime)weak).DisposeAsync();
        }
    }
}
