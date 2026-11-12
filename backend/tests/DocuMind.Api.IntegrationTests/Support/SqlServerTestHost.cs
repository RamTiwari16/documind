using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>
/// Finds a real SQL Server for the integration tests (ADR-005: no SQLite or in-memory stand-in, because the schema, the
/// unique indexes, the rowversion concurrency token and the Identity tables must behave exactly as in production).
/// Order: DOCUMIND_TEST_SQLSERVER connection string, then Windows LocalDB, then a Testcontainers SQL Server (Docker).
/// Each test class gets its own throw-away database, created with the real migrations.
/// </summary>
internal static class SqlServerTestHost
{
    public const string ConnectionStringVariable = "DOCUMIND_TEST_SQLSERVER";
    public const string RequiredVariable = "DOCUMIND_REQUIRE_SQLSERVER";
    private const string LocalDbConnection = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;TrustServerCertificate=true";

    // Same pin as docker-compose.yml.
    private const string ContainerImage = "mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04";

    private static readonly Lazy<bool> LocalDbPresent = new(ProbeLocalDb);
    private static readonly Lazy<Task<string>> ServerConnection = new(ResolveServerConnectionAsync);
    private static MsSqlContainer? _container;

    /// <summary>CI sets this so a missing SQL Server FAILS the run instead of skipping every API test.</summary>
    public static bool IsRequired => Environment.GetEnvironmentVariable(RequiredVariable) == "1";

    /// <summary>Cheap, synchronous check used by the skip attributes. It does not start anything.</summary>
    public static bool IsAvailable(out string reason)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringVariable)) ||
            (OperatingSystem.IsWindows() && LocalDbPresent.Value) ||
            DockerLooksReachable())
        {
            reason = string.Empty;
            return true;
        }

        reason =
            $"No SQL Server available for integration tests. Set {ConnectionStringVariable}, install SQL Server LocalDB (Windows) " +
            "or Docker (Testcontainers). See docs/adr/005-integration-tests-use-real-sql-server.md.";
        return false;
    }

    /// <summary>Creates an empty database with a unique name and returns its connection string and a way to drop it.</summary>
    public static async Task<TestDatabase> CreateDatabaseAsync()
    {
        var server = await ServerConnection.Value;
        var name = $"DocuMindTest_{Guid.NewGuid():N}";

        await using (var connection = new SqlConnection(server))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{name}]";
            await command.ExecuteNonQueryAsync();
        }

        var builder = new SqlConnectionStringBuilder(server) { InitialCatalog = name };
        return new TestDatabase(name, builder.ConnectionString, server);
    }

    /// <summary>A database name that does NOT exist yet (for testing "create it on first start"), with a way to drop it afterwards.</summary>
    public static async Task<TestDatabase> ReserveMissingDatabaseAsync()
    {
        var server = await ServerConnection.Value;
        var name = $"DocuMindTest_{Guid.NewGuid():N}";
        var builder = new SqlConnectionStringBuilder(server) { InitialCatalog = name };
        return new TestDatabase(name, builder.ConnectionString, server);
    }

    private static async Task<string> ResolveServerConnectionAsync()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        if (OperatingSystem.IsWindows() && LocalDbPresent.Value)
        {
            return LocalDbConnection;
        }

        _container = new MsSqlBuilder(ContainerImage).Build();
        await _container.StartAsync();
        return _container.GetConnectionString();
    }

    internal static bool DockerLooksReachable() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCKER_HOST")) ||
        File.Exists("/var/run/docker.sock") ||
        (OperatingSystem.IsWindows() && File.Exists(@"\\.\pipe\docker_engine"));

    private static bool ProbeLocalDb()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("sqllocaldb", "info")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            return process is not null && process.WaitForExit(10_000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // sqllocaldb is not installed
        }
    }

    internal sealed class TestDatabase(string name, string connectionString, string serverConnectionString)
    {
        public string ConnectionString { get; } = connectionString;

        public async Task DropAsync()
        {
            // Pooled connections would keep the database busy and make DROP fail.
            SqlConnection.ClearAllPools();

            await using var connection = new SqlConnection(serverConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
            await command.ExecuteNonQueryAsync();
        }
    }
}
