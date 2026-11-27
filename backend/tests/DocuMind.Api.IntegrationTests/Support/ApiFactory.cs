using System.Reflection;
using System.Security.Cryptography;
using DocuMind.Application.Chats;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>
/// The real API (real middleware, real EF Core, real migrations) against its own SQL Server database. Secrets are random
/// per run: nothing in the tests is a usable credential anywhere else.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private SqlServerTestHost.TestDatabase? _database;
    private readonly List<Type> _probeControllers = [];
    private readonly string _storageRoot = Path.Combine(Path.GetTempPath(), "documind-api-" + Guid.NewGuid().ToString("N"));

    public string AdminPassword { get; } = TestSecrets.Password();

    public string ManagerPassword { get; } = TestSecrets.Password();

    public string ViewerPassword { get; } = TestSecrets.Password();

    public string JwtSigningKey { get; } = TestSecrets.HexKey();

    /// <summary>Signs the tool context tokens (M6). Random per run and different from the access-token key and the internal API key.</summary>
    public string ToolsContextTokenKey { get; } = TestSecrets.HexKey();

    /// <summary>The shared secret the API would send to the AI service. Random per run; the fake client below never sends it anywhere.</summary>
    public string InternalApiKey { get; } = TestSecrets.HexKey();

    /// <summary>The AI service of this host: scripted by the test. Every test host uses it instead of the real HTTP client.</summary>
    public FakeAiChatClient AiClient { get; } = new();

    /// <summary>Where this factory's API stores uploads (a throw-away directory, removed with the factory).</summary>
    public string StorageRoot => _storageRoot;

    /// <summary>The connection string of this factory's own database (null when the factory uses none).</summary>
    public string? DatabaseConnectionString => _database?.ConnectionString;

    public const string AdminEmail = "admin@documind.local";
    public const string ManagerEmail = "manager@documind.local";
    public const string ViewerEmail = "viewer@documind.local";

    /// <summary>Overrides applied on top of the defaults below (a test class can tighten a limit, for example).</summary>
    protected virtual IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>();

    /// <summary>Lets a derived factory register extra test services (a log sink, a start-up filter).</summary>
    protected virtual void ConfigureExtraServices(IServiceCollection services)
    {
    }

    /// <summary>A test-only controller served next to the real ones (only this factory's host sees it).</summary>
    protected void AddProbeController<T>()
        where T : ControllerBase => _probeControllers.Add(typeof(T));

    /// <summary>False for tests that only need the app to start (no database is created or contacted).</summary>
    protected virtual bool UseDatabase => true;

    public async Task InitializeAsync()
    {
        if (!UseDatabase || !SqlServerTestHost.IsAvailable(out _))
        {
            return; // the tests are skipped (or need no database); do not fail the fixture
        }

        _database = await SqlServerTestHost.CreateDatabaseAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        if (Directory.Exists(_storageRoot))
        {
            Directory.Delete(_storageRoot, recursive: true);
        }

        if (_database is not null)
        {
            await _database.DropAsync();
        }
    }

    // WebApplicationFactory finds the host by listening for the entry point's "host building" events, and that listener is
    // process-wide. With several factories starting at once (xUnit runs test classes in parallel) one factory's settings can
    // land on another's host. Building hosts one at a time removes the race; the tests themselves still run in parallel.
    private static readonly object HostCreationGate = new();

    protected override IHost CreateHost(IHostBuilder builder)
    {
        lock (HostCreationGate)
        {
            return base.CreateHost(builder);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = _database?.ConnectionString ?? "Server=not-used;Database=not-used",
            ["Database:MigrateOnStartup"] = _database is null ? "false" : "true",
            ["Jwt:SigningKey"] = JwtSigningKey,
            ["Tools:ContextTokenKey"] = ToolsContextTokenKey,
            ["Seed:AdminPassword"] = _database is null ? null : AdminPassword,
            ["Seed:ManagerPassword"] = _database is null ? null : ManagerPassword,
            ["Seed:ViewerPassword"] = _database is null ? null : ViewerPassword,
            ["RateLimiting:LoginPerMinute"] = "10000",
            ["RateLimiting:RefreshPerMinute"] = "10000",
            ["RateLimiting:UploadPerMinute"] = "10000",
            ["RateLimiting:ChatPerMinute"] = "10000",
            ["RateLimiting:ChatConcurrentPerUser"] = "50",
            // The AI service is never contacted (the fake client replaces the HTTP one), but the options are validated at start-up.
            ["AiService:BaseUrl"] = "http://ai-service.invalid:8000",
            ["AiService:InternalApiKey"] = InternalApiKey,
            ["Cors:AllowedOrigins:0"] = "http://localhost:4200",
            ["Storage:RootPath"] = _storageRoot,
            // No broker and no background jobs unless a test asks for them: the outbox rows stay put and can be inspected.
            ["RabbitMq:Enabled"] = "false",
            ["Documents:BackgroundJobs"] = "false",
        };

        foreach (var (key, value) in ExtraSettings)
        {
            settings[key] = value;
        }

        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAiChatClient>();
            services.AddSingleton<IAiChatClient>(AiClient);

            if (_probeControllers.Count > 0)
            {
                services.AddControllers().PartManager.ApplicationParts.Add(new ProbeControllersPart(_probeControllers));
            }

            ConfigureExtraServices(services);
        });
    }

    /// <summary>A client that does not manage cookies itself: tests read and send the refresh cookie explicitly.</summary>
    public ApiClient NewClient() => new(CreateClient(new WebApplicationFactoryClientOptions
    {
        HandleCookies = false,
        AllowAutoRedirect = false,
        BaseAddress = new Uri("https://localhost"),
    }));
}

/// <summary>Exactly the listed controller types, so a probe controller is served only by the factory that asked for it.</summary>
internal sealed class ProbeControllersPart(IEnumerable<Type> types) : ApplicationPart, IApplicationPartTypeProvider
{
    public override string Name => "DocuMind.Api.IntegrationTests.Probes";

    public IEnumerable<TypeInfo> Types => types.Select(type => type.GetTypeInfo());
}

internal static class TestSecrets
{
    /// <summary>Random, and always meets the password policy (12+ chars, upper, lower, digit).</summary>
    public static string Password() => "Aa1-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public static string HexKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}

/// <summary>The app with no database: proves it starts and serves /health without touching SQL Server.</summary>
public sealed class NoDatabaseApiFactory : ApiFactory
{
    protected override bool UseDatabase => false;
}
