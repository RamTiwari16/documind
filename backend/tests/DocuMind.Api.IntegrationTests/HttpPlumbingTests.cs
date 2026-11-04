using System.Text.Json;
using DocuMind.Api.Folders;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criterion A10: headers, correlation id, ProblemDetails shape, CORS and host filtering.</summary>
public class HttpPlumbingTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;
    private ApiClient Client => _world.Client;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : string.Empty;

    // --- security headers -----------------------------------------------------------------------------------------------

    [SqlServerTheory]
    [InlineData("/health", false)]
    [InlineData("/api/me", true)]
    [InlineData("/api/folders", true)]
    [InlineData("/api/does-not-exist", true)]
    public async Task Every_response_carries_the_security_headers(string path, bool signedIn)
    {
        var response = await Client.GetAsync(path, signedIn ? _world.Viewer.Token : null);

        Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
        Header(response, "Referrer-Policy").ShouldBe("no-referrer");
        Header(response, "Content-Security-Policy").ShouldContain("frame-ancestors 'none'");
        Header(response, "Content-Security-Policy").ShouldContain("default-src 'none'");
        Header(response, "X-Frame-Options").ShouldBe("DENY");
        Header(response, "Permissions-Policy").ShouldContain("camera=()");
    }

    [SqlServerFact]
    public async Task Error_responses_also_carry_the_security_headers()
    {
        var unauthorized = await Client.GetAsync("/api/me");
        var forbidden = await Client.GetAsync("/api/admin/users", _world.Viewer.Token);

        foreach (var response in new[] { unauthorized, forbidden })
        {
            Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
            Header(response, "Content-Security-Policy").ShouldContain("frame-ancestors 'none'");
        }
    }

    [SqlServerTheory]
    [InlineData("POST", "/api/auth/login")]
    [InlineData("GET", "/api/me")]
    [InlineData("GET", "/api/folders")]
    [InlineData("GET", "/api/admin/users")]
    public async Task Everything_under_api_is_marked_no_store(string method, string path)
    {
        var response = await Client.SendAsync(
            new HttpMethod(method), path, method == "POST" ? new { email = ApiFactory.ViewerEmail, password = factory.ViewerPassword } : null, _world.Admin.Token);

        Header(response, "Cache-Control").ShouldContain("no-store");
    }

    // --- correlation id ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_safe_correlation_id_is_echoed_and_a_missing_one_is_generated()
    {
        var supplied = await Client.SendAsync(HttpMethod.Get, "/health", null, null, headers: new Dictionary<string, string> { ["X-Correlation-Id"] = "my-trace_01.A" });
        var generated = await Client.GetAsync("/health");

        Header(supplied, "X-Correlation-Id").ShouldBe("my-trace_01.A");
        Header(generated, "X-Correlation-Id").ShouldMatch("^[0-9a-f]{32}$");
    }

    [SqlServerTheory]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("new\\nline")]
    [InlineData("<script>alert(1)</script>")]
    public async Task An_unsafe_correlation_id_is_replaced_not_echoed(string unsafeId)
    {
        var response = await Client.SendAsync(HttpMethod.Get, "/health", null, null, headers: new Dictionary<string, string> { ["X-Correlation-Id"] = unsafeId });

        Header(response, "X-Correlation-Id").ShouldNotBe(unsafeId);
        Header(response, "X-Correlation-Id").ShouldMatch("^[0-9a-f]{32}$");
    }

    [SqlServerFact]
    public async Task A_correlation_id_that_is_too_long_is_replaced()
    {
        var response = await Client.SendAsync(HttpMethod.Get, "/health", null, null, headers: new Dictionary<string, string> { ["X-Correlation-Id"] = new string('a', 65) });

        Header(response, "X-Correlation-Id").Length.ShouldBe(32);
    }

    [SqlServerFact]
    public async Task Problem_details_repeat_the_correlation_id_so_a_user_can_quote_it()
    {
        var response = await Client.SendAsync(HttpMethod.Get, "/api/admin/users", null, _world.Viewer.Token, headers: new Dictionary<string, string> { ["X-Correlation-Id"] = "quote-me-42" });

        (await ApiClient.ReadJsonAsync(response)).GetProperty("correlationId").GetString().ShouldBe("quote-me-42");
    }

    // --- ProblemDetails ------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Each_error_status_is_a_problem_details_document_with_a_code()
    {
        var cases = new (HttpResponseMessage Response, HttpStatusCode Status)[]
        {
            (await Client.GetAsync("/api/me"), HttpStatusCode.Unauthorized),
            (await Client.GetAsync("/api/admin/users", _world.Viewer.Token), HttpStatusCode.Forbidden),
            (await Client.GetAsync($"/api/folders/{Guid.NewGuid()}", _world.Viewer.Token), HttpStatusCode.NotFound),
            (await Client.PostAsync("/api/folders", new { name = "Public Circulars" }, _world.Admin.Token), HttpStatusCode.Conflict),
            (await Client.PostAsync("/api/folders", new { name = "" }, _world.Admin.Token), HttpStatusCode.BadRequest),
        };

        foreach (var (response, status) in cases)
        {
            response.StatusCode.ShouldBe(status);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json", status.ToString());
            var problem = await ApiClient.ReadJsonAsync(response);
            problem.GetProperty("status").GetInt32().ShouldBe((int)status);
            problem.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
        }
    }

    [SqlServerFact]
    public async Task A_validation_problem_lists_the_failing_fields_in_camel_case()
    {
        var response = await Client.SendAsync(HttpMethod.Post, "/api/admin/users", """{"email":"nope","displayName":"","password":"x","role":"Viewer","language":"fr"}""", _world.Admin.Token);

        var errors = (await ApiClient.ReadJsonAsync(response)).GetProperty("errors");

        errors.EnumerateObject().Select(p => p.Name).ShouldBe(["email", "displayName", "password", "language"], ignoreOrder: true);
        errors.GetProperty("email").EnumerateArray().ShouldNotBeEmpty();
    }

    // --- CORS ----------------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_preflight_from_the_configured_origin_is_allowed_with_credentials()
    {
        var response = await Client.SendAsync(
            HttpMethod.Options, "/api/auth/refresh", null, null, origin: "http://localhost:4200",
            headers: new Dictionary<string, string> { ["Access-Control-Request-Method"] = "POST", ["Access-Control-Request-Headers"] = "authorization,content-type" });

        Header(response, "Access-Control-Allow-Origin").ShouldBe("http://localhost:4200");
        Header(response, "Access-Control-Allow-Credentials").ShouldBe("true");
    }

    [SqlServerTheory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:4201")]
    [InlineData("null")]
    public async Task A_preflight_from_any_other_origin_gets_no_cors_permission(string origin)
    {
        var response = await Client.SendAsync(
            HttpMethod.Options, "/api/auth/refresh", null, null, origin: origin,
            headers: new Dictionary<string, string> { ["Access-Control-Request-Method"] = "POST" });

        Header(response, "Access-Control-Allow-Origin").ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task A_simple_request_from_a_foreign_origin_gets_no_allow_origin_header()
    {
        var response = await Client.SendAsync(HttpMethod.Get, "/health", null, null, origin: "https://evil.example");

        Header(response, "Access-Control-Allow-Origin").ShouldBeEmpty();
    }

    // --- host filtering -----------------------------------------------------------------------------------------------------

    [SqlServerTheory]
    [InlineData("evil.example")]
    [InlineData("attacker.localhost.evil.example")]
    public async Task A_request_for_an_unlisted_host_is_refused(string host)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = host;

        var response = await Client.Http.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerTheory]
    [InlineData("localhost")]
    [InlineData("localhost:5080")]
    [InlineData("127.0.0.1:5080")]
    [InlineData("api")]
    public async Task The_listed_hosts_are_served(string host)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = host;

        var response = await Client.Http.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // --- forwarded headers ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Forwarded_headers_from_an_untrusted_caller_are_ignored()
    {
        // Nothing is trusted unless ForwardedHeaders:TrustedNetworks is configured, so a spoofed address changes nothing.
        var response = await Client.SendAsync(
            HttpMethod.Get, "/health", null, null,
            headers: new Dictionary<string, string> { ["X-Forwarded-For"] = "203.0.113.9", ["X-Forwarded-Proto"] = "https", ["X-Forwarded-Host"] = "evil.example" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>()
            .Value.ForwardedHeaders.ShouldBe(Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.None);
    }

    // --- request size ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task An_oversized_request_body_is_refused_with_413_before_it_is_read()
    {
        var huge = $$"""{"email":"a@b.c","password":"{{new string('x', 70_000)}}"}""";

        var response = await Client.SendAsync(HttpMethod.Post, "/api/auth/login", huge);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await ApiClient.ReadJsonAsync(response)).GetProperty("code").GetString().ShouldBe("Request.TooLarge");
    }

    [SqlServerFact]
    public async Task The_largest_legitimate_body_fits_under_the_limit()
    {
        var grants = Enumerable.Range(0, 500).Select(_ => new GrantDto(Guid.NewGuid(), Domain.Folders.FolderAccessLevel.Write)).ToList();
        var json = System.Text.Json.JsonSerializer.Serialize(new SetPermissionsRequest(grants), ApiClient.Json);

        json.Length.ShouldBeLessThan(64 * 1024);
        var response = await Client.SendAsync(HttpMethod.Put, $"/api/folders/{_world.CircularsId}/permissions", json, _world.Admin.Token);

        // Accepted by the size limit; refused later because those users do not exist (400), not because of the size (413).
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerFact]
    public async Task The_server_software_is_not_advertised()
    {
        var response = await Client.GetAsync("/health");

        response.Headers.Contains("Server").ShouldBeFalse();
        response.Headers.Contains("X-Powered-By").ShouldBeFalse();
    }

    [SqlServerFact]
    public async Task The_json_bodies_use_camel_case_property_names()
    {
        var response = await Client.GetAsync("/api/folders", _world.Admin.Token);

        var first = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().First();

        first.EnumerateObject().Select(p => p.Name).ShouldBe(["id", "name", "description", "canWrite"], ignoreOrder: true);
    }
}
