using System.Text.Json;
using System.Text.Json.Nodes;

namespace DocuMind.Api.IntegrationTests;

/// <summary>The API describes itself only when asked to (<c>OpenApi:Enabled</c>), and then the description must be good enough to generate a client from (ADR-015).</summary>
public sealed class OpenApiEnabledFactory : ApiFactory
{
    protected override bool UseDatabase => false;

    protected override IReadOnlyDictionary<string, string?> ExtraSettings { get; } =
        new Dictionary<string, string?> { ["OpenApi:Enabled"] = "true" };
}

public sealed class OpenApiContractTests(OpenApiEnabledFactory enabled, NoDatabaseApiFactory disabled)
    : IClassFixture<OpenApiEnabledFactory>, IClassFixture<NoDatabaseApiFactory>
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    [Theory]
    [InlineData("/openapi/v1.json")]
    [InlineData("/scalar/v1")]
    [InlineData("/scalar")]
    public async Task The_contract_is_not_served_unless_it_is_switched_on(string path)
    {
        using var response = await disabled.NewClient().GetAsync(path);

        // Default-deny: an unknown route asks for authentication, so a switched-off contract cannot be told from any other missing route.
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_contract_is_served_to_an_anonymous_caller_when_it_is_switched_on()
    {
        using var response = await enabled.NewClient().GetAsync("/openapi/v1.json");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
    }

    [Fact]
    public async Task Switching_the_contract_on_does_not_open_any_other_route()
    {
        var client = enabled.NewClient();

        foreach (var path in new[] { "/api/me", "/api/folders", "/api/admin/users", "/api/admin/audit", "/api/chats", "/api/me/memories" })
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, path);
        }
    }

    [Fact]
    public async Task The_committed_snapshot_matches_the_live_document()
    {
        var live = await LiveDocumentAsync();
        var snapshotPath = SnapshotPath();

        if (Environment.GetEnvironmentVariable("DOCUMIND_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
            await File.WriteAllTextAsync(snapshotPath, live);
        }

        File.Exists(snapshotPath).ShouldBeTrue(
            $"Missing {snapshotPath}. Run the tests once with DOCUMIND_UPDATE_OPENAPI=1, then `npm run api:generate` in frontend/.");
        var committed = (await File.ReadAllTextAsync(snapshotPath)).Replace("\r\n", "\n");

        committed.ShouldBe(
            live,
            "The API changed and openapi/documind.v1.json did not. Run the tests with DOCUMIND_UPDATE_OPENAPI=1, then `npm run api:generate` in frontend/, and commit both.");
    }

    [Fact]
    public async Task Every_operation_has_an_id_and_a_documented_outcome()
    {
        var document = JsonNode.Parse(await LiveDocumentAsync())!;
        var problems = new List<string>();

        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                var where = $"{method.ToUpperInvariant()} {path}";
                if (operation!["operationId"] is null)
                {
                    problems.Add($"{where}: no operationId (the generated client function name)");
                }

                var responses = operation["responses"]?.AsObject();
                var success = responses?.FirstOrDefault(pair => pair.Key.StartsWith('2')).Value;
                if (success is null)
                {
                    problems.Add($"{where}: no 2xx response is documented");
                    continue;
                }

                // 202 and 204 have no body by design.
                var hasNoBody = responses!.Any(pair => pair.Key is "202" or "204");
                var hasSchema = success["content"]?.AsObject().Any(media => media.Value?["schema"] is not null) == true;
                if (!hasNoBody && !hasSchema)
                {
                    problems.Add($"{where}: the success response has no schema");
                }
            }
        }

        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task The_memory_endpoints_are_in_the_contract_with_their_operation_ids_and_need_a_token_and_there_is_no_post()
    {
        var document = JsonNode.Parse(await LiveDocumentAsync())!;
        var paths = document["paths"]!.AsObject();

        var list = paths["/api/me/memories"]!["get"]!;
        list["operationId"]!.GetValue<string>().ShouldBe("ListMyMemories");
        list["security"].ShouldBeOfType<JsonArray>().Count.ShouldBeGreaterThan(0);
        var schema = list["responses"]!["200"]!["content"]!["application/json"]!["schema"]!;
        schema["type"]!.GetValue<string>().ShouldBe("array");
        schema["items"]!["$ref"]!.GetValue<string>().ShouldEndWith("/MemoryItem");
        document["components"]!["schemas"]!["MemoryItem"]!["properties"]!.AsObject().Select(p => p.Key)
            .ShouldBe(["id", "text", "createdAt"], ignoreOrder: true);

        var delete = paths["/api/me/memories/{id}"]!["delete"]!;
        delete["operationId"]!.GetValue<string>().ShouldBe("DeleteMyMemory");
        delete["security"].ShouldBeOfType<JsonArray>().Count.ShouldBeGreaterThan(0);
        delete["responses"]!.AsObject().ContainsKey("204").ShouldBeTrue();

        // Memories are created only by the chat: the contract has no way to create one.
        paths["/api/me/memories"]!.AsObject().ContainsKey("post").ShouldBeFalse();
    }

    [Fact]
    public async Task Enums_are_described_as_their_names()
    {
        var document = JsonNode.Parse(await LiveDocumentAsync())!;
        var schemas = document["components"]!["schemas"]!.AsObject();

        var numeric = schemas
            .Where(pair => pair.Value!["enum"] is JsonArray values && values.Any(value => value is JsonValue json && json.TryGetValue<long>(out _)))
            .Select(pair => pair.Key)
            .ToList();

        numeric.ShouldBeEmpty("The wire format of an enum is its name (StrictEnumConverter), so the contract must say so.");
        schemas["Role"]!["enum"]!.AsArray().Select(value => value!.GetValue<string>()).ShouldBe(["Viewer", "Manager", "Admin"], ignoreOrder: true);
    }

    [Fact]
    public async Task Signing_in_is_the_only_thing_that_does_not_need_a_token()
    {
        var document = JsonNode.Parse(await LiveDocumentAsync())!;

        document["components"]!["securitySchemes"]!["Bearer"]!["scheme"]!.GetValue<string>().ShouldBe("bearer");

        var anonymous = new List<string>();
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                var needsToken = operation!["security"] is JsonArray { Count: > 0 };
                if (!needsToken)
                {
                    anonymous.Add($"{method.ToUpperInvariant()} {path}");
                }
            }
        }

        anonymous.ShouldBe(["POST /api/auth/login", "POST /api/auth/logout", "POST /api/auth/refresh"], ignoreOrder: true);
    }

    private async Task<string> LiveDocumentAsync()
    {
        using var response = await enabled.NewClient().GetAsync("/openapi/v1.json");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Normalised (indented, LF) so the snapshot diffs cleanly and does not depend on the platform's line endings.
        var node = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return node.ToJsonString(Pretty).Replace("\r\n", "\n") + "\n";
    }

    /// <summary>backend/openapi/documind.v1.json, found by walking up from the test binaries to the solution.</summary>
    private static string SnapshotPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DocuMind.sln")))
            {
                return Path.Combine(directory.FullName, "openapi", "documind.v1.json");
            }
        }

        throw new InvalidOperationException("DocuMind.sln was not found above the test binaries.");
    }
}
