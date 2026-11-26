using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static DocuMind.Api.IntegrationTests.Support.ContextTokenForge;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Acceptance criterion N1: the context token (own key, own audience, 120 seconds at most, bound to user and chat, no role and no
/// e-mail) and the start-up guard for its key. No database and no network.
/// </summary>
public class ContextTokenTests
{
    private sealed class TestClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static readonly DateTimeOffset Start = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private readonly TestClock _clock = new(Start);
    private readonly string _key = TestSecrets.HexKey();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _chat = Guid.NewGuid();

    private ContextTokenService Service(string? key = null, int seconds = 120) =>
        new(Options.Create(new ToolsOptions { ContextTokenKey = key ?? _key, ContextTokenSeconds = seconds }), _clock);

    private static async Task<ContextTokenClaims?> ValidateAsync(ContextTokenService service, string? token) =>
        await service.ValidateAsync(token, CancellationToken.None);

    // --- a valid token -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_token_is_valid_for_the_user_and_chat_it_was_issued_for()
    {
        var service = Service();

        var token = service.Issue(_user, _chat);
        var claims = await ValidateAsync(service, token.Value);

        claims.ShouldNotBeNull();
        claims.UserId.ShouldBe(_user);
        claims.ChatId.ShouldBe(_chat);
        claims.TokenId.ShouldNotBeNullOrWhiteSpace();
        claims.ExpiresAt.ShouldBe(Start.AddSeconds(120));
        token.ExpiresAt.ShouldBe(Start.AddSeconds(120));
    }

    [Fact]
    public async Task Every_token_has_its_own_id_so_the_call_cap_is_per_token()
    {
        var service = Service();

        var first = (await ValidateAsync(service, service.Issue(_user, _chat).Value))!;
        var second = (await ValidateAsync(service, service.Issue(_user, _chat).Value))!;

        first.TokenId.ShouldNotBe(second.TokenId);
    }

    [Fact]
    public void The_token_carries_sub_chat_jti_iat_exp_and_its_own_audience_and_no_role_no_email_no_name()
    {
        var token = new JsonWebTokenHandler().ReadJsonWebToken(Service().Issue(_user, _chat).Value);

        token.Audiences.ShouldBe(["documind-tools"]);
        token.Alg.ShouldBe(SecurityAlgorithms.HmacSha256);
        token.GetClaim("sub").Value.ShouldBe(_user.ToString());
        token.GetClaim("chat").Value.ShouldBe(_chat.ToString());
        token.GetClaim("jti").Value.ShouldNotBeNullOrWhiteSpace();
        token.GetClaim("iat").ShouldNotBeNull();
        token.GetClaim("exp").ShouldNotBeNull();
        token.Claims.Select(c => c.Type).ShouldAllBe(type => new[] { "sub", "chat", "jti", "iat", "exp", "nbf", "aud", "iss" }.Contains(type), "no role, no e-mail, nothing else");
    }

    [Fact]
    public void The_token_lifetime_is_the_configured_number_of_seconds_and_never_more_than_120()
    {
        static long Seconds(string jwt)
        {
            var token = new JsonWebTokenHandler().ReadJsonWebToken(jwt);
            return long.Parse(token.GetClaim("exp").Value, System.Globalization.CultureInfo.InvariantCulture)
                - long.Parse(token.GetClaim("iat").Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        Seconds(Service(seconds: 60).Issue(_user, _chat).Value).ShouldBe(60);
        Seconds(Service(seconds: 120).Issue(_user, _chat).Value).ShouldBe(120);
        Seconds(Service(seconds: 500).Issue(_user, _chat).Value).ShouldBeLessThanOrEqualTo(120);
    }

    // --- refused tokens ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_token_is_valid_up_to_its_expiry_and_refused_after_it()
    {
        var service = Service();
        var token = service.Issue(_user, _chat).Value;

        _clock.UtcNow = Start.AddSeconds(119);
        (await ValidateAsync(service, token)).ShouldNotBeNull();

        _clock.UtcNow = Start.AddSeconds(121);
        (await ValidateAsync(service, token)).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_signed_with_another_key_is_refused()
    {
        var forged = Forge(TestSecrets.HexKey(), _user, _chat, Start, TimeSpan.FromSeconds(60));

        (await ValidateAsync(Service(), forged)).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_with_the_right_key_and_claims_is_accepted_so_the_forgery_helper_itself_is_sound()
    {
        var good = Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(60));

        (await ValidateAsync(Service(), good)).ShouldNotBeNull();
    }

    [Fact]
    public async Task An_access_token_is_not_a_context_token_wrong_audience_and_wrong_key()
    {
        var jwtKey = TestSecrets.HexKey();
        var accessToken = new JwtAccessTokenService(Options.Create(new JwtOptions { SigningKey = jwtKey }), _clock)
            .Issue(new DocuMind.Application.Identity.UserAccount(_user, "a@documind.test", "A", DocuMind.Domain.Contracts.Identity.Role.Admin, "QA", "en", "stamp", false));

        (await ValidateAsync(Service(), accessToken.Value)).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_for_another_audience_is_refused_even_with_the_right_key()
    {
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(60), audience: "documind-api"))).ShouldBeNull();
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(60), audience: "documind-tools-x"))).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_from_another_issuer_is_refused()
    {
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(60), issuer: "someone-else"))).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_that_lives_longer_than_120_seconds_is_refused_even_with_the_right_key()
    {
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(121)))).ShouldBeNull();
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromMinutes(15)))).ShouldBeNull();
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(120)))).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_token_without_a_chat_or_without_an_id_or_with_ids_that_are_not_guids_is_refused()
    {
        (await ValidateAsync(Service(), Forge(_key, _user, null, Start, TimeSpan.FromSeconds(60)))).ShouldBeNull();
        (await ValidateAsync(Service(), Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(60), jti: null))).ShouldBeNull();
        (await ValidateAsync(Service(), Forge(_key, Guid.Empty, _chat, Start, TimeSpan.FromSeconds(60)))).ShouldBeNull();
        (await ValidateAsync(Service(), Forge(_key, _user, Guid.Empty, Start, TimeSpan.FromSeconds(60)))).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_that_is_not_signed_with_hs256_is_refused()
    {
        var hs512 = Forge(_key, _user, _chat, Start, TimeSpan.FromSeconds(60), algorithm: SecurityAlgorithms.HmacSha512);

        (await ValidateAsync(Service(), hs512)).ShouldBeNull();
    }

    [Fact]
    public async Task An_unsigned_token_alg_none_is_refused()
    {
        static string B64(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var exp = Start.AddSeconds(60).ToUnixTimeSeconds();
        var unsigned = $"{B64("""{"alg":"none","typ":"JWT"}""")}.{B64($$"""{"sub":"{{_user}}","chat":"{{_chat}}","jti":"x","aud":"documind-tools","iss":"{{ContextTokenService.Issuer}}","exp":{{exp}}}""")}.";

        (await ValidateAsync(Service(), unsigned)).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_whose_payload_was_changed_after_signing_is_refused()
    {
        var service = Service();
        var genuine = service.Issue(_user, _chat).Value;
        var parts = genuine.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1])).Replace(_chat.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal);
        var tampered = $"{parts[0]}.{Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload))}.{parts[2]}";

        (await ValidateAsync(service, tampered)).ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-jwt")]
    [InlineData("a.b.c")]
    [InlineData("Bearer abc")]
    public async Task Garbage_is_refused_without_an_exception(string? token)
    {
        (await ValidateAsync(Service(), token)).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_that_is_far_too_long_is_refused_without_being_parsed()
    {
        (await ValidateAsync(Service(), new string('a', 100_000))).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_of_another_instance_with_another_key_is_refused()
    {
        var other = Service(key: TestSecrets.HexKey());

        (await ValidateAsync(Service(), other.Issue(_user, _chat).Value)).ShouldBeNull();
    }

    // --- start-up guard ------------------------------------------------------------------------------------------------------------

    /// <summary>The validator sees the two other secrets through the options (the wiring copies them from <c>Jwt:SigningKey</c> and <c>AiService:InternalApiKey</c>).</summary>
    private sealed class ValidatorFor(string jwtKey, string internalKey)
    {
        public ValidateOptionsResult Validate(string? name, ToolsOptions options)
        {
            options.AccessTokenKey = jwtKey;
            options.InternalApiKey = internalKey;
            return new ToolsOptionsValidator().Validate(name, options);
        }
    }

    private static ValidatorFor Validator(string jwtKey, string internalKey) => new(jwtKey, internalKey);

    private static string Failures(ValidateOptionsResult result) => string.Join(" | ", result.Failures ?? []);

    [Fact]
    public void A_random_key_different_from_the_other_two_is_accepted()
    {
        Validator(TestSecrets.HexKey(), TestSecrets.HexKey()).Validate(null, new ToolsOptions { ContextTokenKey = TestSecrets.HexKey() }).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_context_token_key_is_refused(string key)
    {
        var result = Validator(TestSecrets.HexKey(), TestSecrets.HexKey()).Validate(null, new ToolsOptions { ContextTokenKey = key });

        result.Failed.ShouldBeTrue();
        Failures(result).ShouldContain("Tools:ContextTokenKey");
    }

    [Fact]
    public void A_context_token_key_shorter_than_32_characters_is_refused_and_never_printed()
    {
        const string shortKey = "k3Y9-short-but-random-ish";

        var text = Failures(Validator(TestSecrets.HexKey(), TestSecrets.HexKey()).Validate(null, new ToolsOptions { ContextTokenKey = shortKey }));

        text.ShouldContain("at least 32");
        text.ShouldNotContain(shortKey);
    }

    [Fact]
    public void A_context_token_key_equal_to_the_jwt_signing_key_is_refused_and_never_printed()
    {
        var shared = TestSecrets.HexKey();

        var text = Failures(Validator(shared, TestSecrets.HexKey()).Validate(null, new ToolsOptions { ContextTokenKey = shared }));

        text.ShouldContain("Jwt:SigningKey");
        text.ShouldNotContain(shared);
    }

    [Fact]
    public void A_context_token_key_equal_to_the_internal_api_key_is_refused_because_the_ai_service_holds_that_one()
    {
        var shared = TestSecrets.HexKey();

        var text = Failures(Validator(TestSecrets.HexKey(), shared).Validate(null, new ToolsOptions { ContextTokenKey = shared }));

        text.ShouldContain("AiService:InternalApiKey");
        text.ShouldNotContain(shared);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(121)]
    [InlineData(3600)]
    public void A_token_lifetime_outside_one_to_120_seconds_is_refused(int seconds)
    {
        var result = Validator(TestSecrets.HexKey(), TestSecrets.HexKey()).Validate(null, new ToolsOptions { ContextTokenKey = TestSecrets.HexKey(), ContextTokenSeconds = seconds });

        result.Failed.ShouldBeTrue();
        Failures(result).ShouldContain("Tools:ContextTokenSeconds");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(120)]
    public void A_token_lifetime_of_one_and_of_120_seconds_is_accepted(int seconds)
    {
        Validator(TestSecrets.HexKey(), TestSecrets.HexKey())
            .Validate(null, new ToolsOptions { ContextTokenKey = TestSecrets.HexKey(), ContextTokenSeconds = seconds }).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void The_defaults_are_120_seconds_5_calls_and_an_8_second_tool_limit()
    {
        var defaults = new ToolsOptions();

        defaults.ContextTokenSeconds.ShouldBe(120);
        defaults.MaxCallsPerToken.ShouldBe(5);
        defaults.ToolTimeoutSeconds.ShouldBe(8, "shorter than the 10 seconds after which the AI service gives up, so the 504 is what it sees");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(20, 10)]
    public void The_edges_of_the_call_cap_and_the_tool_limit_are_accepted(int calls, int timeoutSeconds)
    {
        Validator(TestSecrets.HexKey(), TestSecrets.HexKey())
            .Validate(null, new ToolsOptions { ContextTokenKey = TestSecrets.HexKey(), MaxCallsPerToken = calls, ToolTimeoutSeconds = timeoutSeconds })
            .Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(21, 10)]
    [InlineData(5, 0)]
    [InlineData(5, 11)]
    public void The_call_cap_and_the_tool_limit_are_bounded(int calls, int timeoutSeconds)
    {
        var result = Validator(TestSecrets.HexKey(), TestSecrets.HexKey())
            .Validate(null, new ToolsOptions { ContextTokenKey = TestSecrets.HexKey(), MaxCallsPerToken = calls, ToolTimeoutSeconds = timeoutSeconds });

        result.Failed.ShouldBeTrue();
    }

    [Fact]
    public async Task The_host_refuses_to_start_when_the_two_signing_keys_are_equal()
    {
        var shared = TestSecrets.HexKey();
        using var host = StartupHost(shared, shared);

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain("Tools:ContextTokenKey");
        failure.Message.ShouldNotContain(shared);
    }

    [Fact]
    public async Task The_host_refuses_to_start_without_a_context_token_key()
    {
        using var host = StartupHost(TestSecrets.HexKey(), string.Empty);

        var failure = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());

        failure.Message.ShouldContain("Tools:ContextTokenKey");
    }

    private static Microsoft.Extensions.Hosting.IHost StartupHost(string jwtKey, string toolsKey)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Server=127.0.0.1,1;Database=Nope;User Id=x;Password=y;Connect Timeout=1;Encrypt=False",
            ["Jwt:SigningKey"] = jwtKey,
            ["Tools:ContextTokenKey"] = toolsKey,
            ["Storage:RootPath"] = Path.Combine(Path.GetTempPath(), "documind-startup-" + Guid.NewGuid().ToString("N")),
            ["RabbitMq:Enabled"] = "false",
            ["Documents:BackgroundJobs"] = "false",
            ["AiService:BaseUrl"] = "http://ai-service.invalid:8000",
            ["AiService:InternalApiKey"] = TestSecrets.HexKey(),
        };
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new Microsoft.Extensions.Hosting.HostBuilder().ConfigureServices((_, services) =>
        {
            services.AddLogging();
            services.AddInfrastructure(configuration);
        }).Build();
    }

    [Fact]
    public void The_claims_of_a_token_never_hold_the_signing_key_or_the_role()
    {
        var token = Service().Issue(_user, _chat).Value;
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(token.Split('.')[1]));

        payload.ShouldNotContain(_key);
        using var json = JsonDocument.Parse(payload);
        json.RootElement.EnumerateObject().Select(p => p.Name).ShouldNotContain("role");
        json.RootElement.EnumerateObject().Select(p => p.Name).ShouldNotContain("email");
    }
}
