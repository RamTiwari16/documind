namespace DocuMind.Api.IntegrationTests;

/// <summary>A database-free app whose settings the test overrides, to prove dangerous configuration stops startup.</summary>
public sealed class SettingsOverrideFactory(IReadOnlyDictionary<string, string?> overrides) : ApiFactory
{
    protected override bool UseDatabase => false;

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => overrides;
}

/// <summary>Acceptance criterion A4 (signing-key guard) and the M0 carry-over: refuse to start on weak or missing secrets.</summary>
public class StartupGuardTests
{
    private static Exception StartWith(params (string Key, string? Value)[] settings)
    {
        using var factory = new SettingsOverrideFactory(settings.ToDictionary(s => s.Key, s => s.Value));
        return Should.Throw<Exception>(() => factory.CreateClient());
    }

    [Fact]
    public void A_missing_signing_key_stops_startup()
    {
        StartWith(("Jwt:SigningKey", "")).ToString().ShouldContain("Jwt:SigningKey is not set");
    }

    [Fact]
    public void A_signing_key_shorter_than_32_bytes_stops_startup_and_is_not_printed()
    {
        const string shortKey = "k3Y9-short-but-random-ish";

        var text = StartWith(("Jwt:SigningKey", shortKey)).ToString();

        text.ShouldContain("at least 32 bytes");
        text.ShouldNotContain(shortKey);
    }

    [Theory]
    [InlineData("changeme-changeme-changeme-changeme-1234")]
    [InlineData("your-256-bit-secret-your-256-bit-secret")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("1212121212121212121212121212121212121212")]
    [InlineData("a-very-secret-password-that-is-long-enough")]
    public void A_placeholder_or_low_entropy_signing_key_stops_startup_and_is_not_printed(string key)
    {
        var text = StartWith(("Jwt:SigningKey", key)).ToString();

        text.ShouldContain("looks like a placeholder");
        text.ShouldNotContain(key);
    }

    [Fact]
    public void A_missing_connection_string_stops_startup()
    {
        StartWith(("ConnectionStrings:Default", "")).ToString().ShouldContain("ConnectionStrings:Default is not configured");
    }

    [Theory]
    [InlineData("*")]
    [InlineData("http://localhost:4200/")]
    [InlineData("http://localhost:4200/app")]
    [InlineData("not-a-url")]
    [InlineData("ftp://localhost")]
    public void A_cors_origin_that_is_not_a_plain_origin_stops_startup(string origin)
    {
        StartWith(("Cors:AllowedOrigins:0", origin)).ToString().ShouldContain("Cors:AllowedOrigins");
    }

    [Fact]
    public void Bad_configuration_is_reported_before_the_database_is_touched()
    {
        // The database is unreachable and migration is on. If the database were touched first, this would report a SQL
        // Server timeout instead of the signing-key problem.
        var started = System.Diagnostics.Stopwatch.StartNew();

        var text = StartWith(
            ("Jwt:SigningKey", "short"),
            ("ConnectionStrings:Default", "Server=127.0.0.1,1;Database=Nope;User Id=x;Password=y;Connect Timeout=1;Encrypt=False"),
            ("Database:MigrateOnStartup", "true"),
            ("Database:ConnectTimeoutSeconds", "30")).ToString();

        text.ShouldContain("Jwt:SigningKey");
        text.ShouldNotContain("did not accept connections");
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void A_good_configuration_starts()
    {
        using var factory = new SettingsOverrideFactory(new Dictionary<string, string?> { ["Cors:AllowedOrigins:0"] = "https://documind.example" });

        Should.NotThrow(() => factory.CreateClient());
    }

    [Fact]
    public void A_random_64_hex_character_key_is_accepted()
    {
        using var factory = new SettingsOverrideFactory(new Dictionary<string, string?> { ["Jwt:SigningKey"] = TestSecrets.HexKey() });

        Should.NotThrow(() => factory.CreateClient());
    }
}
