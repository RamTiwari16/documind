using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>Runs once at startup: optionally migrates the schema, then seeds demo data when seed passwords are configured.</summary>
public sealed partial class DatabaseInitializer(
    IServiceScopeFactory scopes,
    IOptions<DatabaseOptions> databaseOptions,
    IOptions<SeedOptions> seedOptions,
    ILogger<DatabaseInitializer> logger)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!databaseOptions.Value.MigrateOnStartup && !seedOptions.Value.HasAnyPassword)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (databaseOptions.Value.MigrateOnStartup)
        {
            await WaitForDatabaseAsync(db, cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            LogMigrationsApplied();
        }

        if (seedOptions.Value.HasAnyPassword)
        {
            await scope.ServiceProvider.GetRequiredService<DemoDataSeeder>().SeedAsync(cancellationToken);
        }
    }

    /// <summary>In Docker the API often starts before SQL Server is ready; wait instead of crashing and restarting.</summary>
    private async Task WaitForDatabaseAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(databaseOptions.Value.ConnectTimeoutSeconds);
        while (true)
        {
            try
            {
                await db.Database.OpenConnectionAsync(cancellationToken);
                await db.Database.CloseConnectionAsync();
                return;
            }
            catch (SqlException ex) when (ex.Number == CannotOpenDatabase)
            {
                // The server answers but the database does not exist yet: that is what Migrate is for.
                return;
            }
            catch (SqlException) when (DateTimeOffset.UtcNow < deadline)
            {
                LogWaitingForSqlServer();
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    private const int CannotOpenDatabase = 4060;

    [LoggerMessage(Level = LogLevel.Information, Message = "Database migrations applied.")]
    private partial void LogMigrationsApplied();

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for SQL Server...")]
    private partial void LogWaitingForSqlServer();
}
