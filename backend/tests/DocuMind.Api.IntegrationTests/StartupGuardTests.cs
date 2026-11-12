using DocuMind.Api.Security;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>A database-free app whose settings the test overrides.</summary>
public sealed class SettingsOverrideFactory(IReadOnlyDictionary<string, string?> overrides) : ApiFactory
{
    protected override bool UseDatabase => false;

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => overrides;
}

/// <summary>
/// Acceptance criterion A4 (signing-key guard) and the M0 carry-over: refuse to start on weak or missing secrets.
/// The rules are tested directly on the option validators, and start-up behaviour on a plain generic host. They deliberately do
/// NOT assert on the exception text of a failed WebApplicationFactory start: when a host fails fast, the factory can surface an
/// ObjectDisposedException from its own entry-point thread instead of the validation error (a harness race, not a product bug).
/// </summary>
public class StartupGuardTests
{
    private static readonly JwtOptionsValidator Jwt = new();

    private static ValidateOptionsResult ValidateKey(string key) =>
        Jwt.Validate(null, new JwtOptions { SigningKey = key });

    private static string Failures(ValidateOptionsResult result) => string.Join(" | ", result.Failures ?? []);

    // --- signing key ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_random_64_hex_character_key_is_accepted()
    {
        ValidateKey(TestSecrets.HexKey()).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_signing_key_is_refused(string key)
    {
        var result = ValidateKey(key);

        result.Failed.ShouldBeTrue();
        Failures(result).ShouldContain("Jwt:SigningKey is not set");
    }

    [Fact]
    public void A_signing_key_shorter_than_32_bytes_is_refused_and_never_printed()
    {
        const string shortKey = "k3Y9-short-but-random-ish";

        var text = Failures(ValidateKey(shortKey));

        text.ShouldContain("at least 32 bytes");
        text.ShouldNotContain(shortKey);
    }

    [Theory]
    [InlineData("changeme-changeme-changeme-changeme-1234")]
    [InlineData("your-256-bit-secret-your-256-bit-secret")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("1212121212121212121212121212121212121212")]
    [InlineData("a-very-secret-password-that-is-long-enough")]
    public void A_placeholder_or_low_entropy_signing_key_is_refused_and_never_printed(string key)
    {
        var text = Failures(ValidateKey(key));

        text.ShouldContain("looks like a placeholder");
        text.ShouldNotContain(key);
    }

    [Fact]
    public void The_token_lifetime_and_issuer_are_validated_too()
    {
        Jwt.Validate(null, new JwtOptions { SigningKey = TestSecrets.HexKey(), AccessTokenMinutes = 0 }).Failed.ShouldBeTrue();
        Jwt.Validate(null, new JwtOptions { SigningKey = TestSecrets.HexKey(), AccessTokenMinutes = 61 }).Failed.ShouldBeTrue();
        Jwt.Validate(null, new JwtOptions { SigningKey = TestSecrets.HexKey(), Issuer = " " }).Failed.ShouldBeTrue();
    }

    // --- CORS origins, connection string, session settings ---------------------------------------------------------------

    [Theory]
    [InlineData("*")]
    [InlineData("http://localhost:4200/")]
    [InlineData("http://localhost:4200/app")]
    [InlineData("not-a-url")]
    [InlineData("ftp://localhost")]
    public void A_cors_origin_that_is_not_a_plain_origin_is_refused(string origin)
    {
        var result = new SecurityOptionsValidator().Validate(null, new SecurityOptions { AllowedOrigins = [origin] });

        result.Failed.ShouldBeTrue();
        Failures(result).ShouldContain("Cors:AllowedOrigins");
    }

    [Theory]
    [InlineData("http://localhost:4200")]
    [InlineData("https://documind.example")]
    public void A_plain_http_or_https_origin_is_accepted(string origin)
    {
        new SecurityOptionsValidator().Validate(null, new SecurityOptions { AllowedOrigins = [origin] }).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void A_missing_connection_string_is_refused()
    {
        var result = new DatabaseOptionsValidator().Validate(null, new DatabaseOptions { ConnectionString = " " });

        result.Failed.ShouldBeTrue();
        Failures(result).ShouldContain("ConnectionStrings:Default is not configured");
    }

    [Fact]
    public void The_session_cap_cannot_be_shorter_than_one_refresh_token()
    {
        var validator = new AuthOptionsValidator();

        validator.Validate(null, new AuthOptions { RefreshTokenDays = 7, MaxSessionDays = 30 }).Succeeded.ShouldBeTrue();
        validator.Validate(null, new AuthOptions { RefreshTokenDays = 7, MaxSessionDays = 3 }).Failed.ShouldBeTrue();
    }

    // --- start-up on a plain generic host (no WebApplicationFactory) -----------------------------------------------------

    private static IHost BuildHost(IDictionary<string, string?> overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Server=127.0.0.1,1;Database=Nope;User Id=x;Password=y;Connect Timeout=1;Encrypt=False",
            ["Jwt:SigningKey"] = TestSecrets.HexKey(),
            ["Storage:RootPath"] = Path.Combine(Path.GetTempPath(), "documind-startup-" + Guid.NewGuid().ToString("N")),
            ["RabbitMq:Enabled"] = "false",
            ["Documents:BackgroundJobs"] = "false",
        };

        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new HostBuilder().ConfigureServices(services =>
        {
            services.AddLogging();
            services.AddInfrastructure(configuration);
        }).Build();
    }

    [Fact]
    public async Task A_bad_signing_key_stops_the_host_with_a_message_that_names_the_setting_but_not_the_value()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Jwt:SigningKey"] = "short" });

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain("Jwt:SigningKey");
        failure.Message.ShouldNotContain("'short'");
    }

    [Fact]
    public async Task A_missing_connection_string_stops_the_host()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = string.Empty });

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain("ConnectionStrings:Default");
    }

    [Fact]
    public async Task Bad_configuration_is_reported_before_the_database_is_touched()
    {
        // The database is unreachable and migration is on. Had the database been touched first, this would report a SQL Server
        // timeout (after the wait below) instead of the signing-key problem.
        using var host = BuildHost(new Dictionary<string, string?>
        {
            ["Jwt:SigningKey"] = "short",
            ["Database:MigrateOnStartup"] = "true",
            ["Database:ConnectTimeoutSeconds"] = "30",
        });
        var started = System.Diagnostics.Stopwatch.StartNew();

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain("Jwt:SigningKey");
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task An_enabled_broker_without_a_login_stops_the_host_and_never_echoes_a_password()
    {
        using var host = BuildHost(new Dictionary<string, string?>
        {
            ["RabbitMq:Enabled"] = "true",
            ["RabbitMq:UserName"] = "documind",
            ["RabbitMq:Password"] = string.Empty,
        });

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain("RabbitMq:UserName");
        failure.Message.ShouldNotContain("documind");
    }

    [Fact]
    public async Task An_enabled_broker_with_a_login_starts_without_connecting_to_anything()
    {
        using var host = BuildHost(new Dictionary<string, string?>
        {
            ["RabbitMq:Enabled"] = "true",
            ["RabbitMq:HostName"] = "broker.invalid",
            ["RabbitMq:UserName"] = "documind",
            ["RabbitMq:Password"] = "broker-password-sentinel",
        });

        await host.StartAsync(); // the consumer connects in the background and keeps trying; start-up does not wait for it
        await host.StopAsync();
    }

    [Theory]
    [InlineData("Storage:RootPath", "")]
    [InlineData("Documents:MaxUploadBytes", "10")]
    [InlineData("Documents:StuckAfter", "00:00:10")]
    [InlineData("Documents:DispatchBatchSize", "0")]
    public async Task Bad_document_settings_stop_the_host_and_name_the_setting(string key, string value)
    {
        using var host = BuildHost(new Dictionary<string, string?> { [key] = value });

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain(key);
    }

    [Fact]
    public async Task A_good_configuration_starts_and_stops()
    {
        using var host = BuildHost(new Dictionary<string, string?>());

        await host.StartAsync();
        await host.StopAsync();
    }

    [SqlServerFact]
    public async Task A_database_that_does_not_exist_yet_is_created_by_the_migration()
    {
        // The first start on a fresh LocalDB or dev server: the server answers, the database is missing (SQL error 4060, wrapped
        // by EF's execution strategy). Migrate creates it instead of the start-up crashing.
        var missing = await SqlServerTestHost.ReserveMissingDatabaseAsync();
        try
        {
            using var host = BuildHost(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = missing.ConnectionString,
                ["Database:MigrateOnStartup"] = "true",
                ["Database:ConnectTimeoutSeconds"] = "20",
            });

            await host.StartAsync();

            using var scope = host.Services.CreateScope();
            var roles = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Roles.CountAsync();
            roles.ShouldBe(3);
            await host.StopAsync();
        }
        finally
        {
            await missing.DropAsync();
        }
    }

    // --- WebApplicationFactory smoke tests (they assert only "starts" / "does not start", never the message) --------------

    [Fact]
    public void The_real_app_starts_with_a_good_configuration()
    {
        using var factory = new SettingsOverrideFactory(new Dictionary<string, string?> { ["Cors:AllowedOrigins:0"] = "https://documind.example" });

        Should.NotThrow(() => factory.CreateClient());
    }

    [Fact]
    public void The_real_app_does_not_start_with_a_bad_signing_key()
    {
        using var factory = new SettingsOverrideFactory(new Dictionary<string, string?> { ["Jwt:SigningKey"] = "short" });

        Should.Throw<Exception>(() => factory.CreateClient());
    }
}
