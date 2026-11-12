using DocuMind.Api.Folders;
using DocuMind.Api.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Acceptance criteria A5-A8, A10 and the spec rule "every endpoint has 401, 403 and 200 tests": ONE table that sends every
/// endpoint as every kind of caller and states exactly what each must receive. A new endpoint without a row here is noticed
/// in review, and a wrong status for any role fails the build.
/// </summary>
public class AccessMatrixTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Row(
        string Name,
        HttpMethod Method,
        Func<SeededWorld, string> Url,
        Func<SeededWorld, object?> Body,
        HttpStatusCode Anonymous,
        HttpStatusCode Viewer,
        HttpStatusCode Manager,
        HttpStatusCode Admin);

    private static readonly Row[] Rows =
    [
        new("GET /api/me", HttpMethod.Get, _ => "/api/me", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        new("GET /api/folders", HttpMethod.Get, _ => "/api/folders", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        new("GET /api/folders/{circulars}", HttpMethod.Get, w => $"/api/folders/{w.CircularsId}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        // The Viewer has no grant on this folder: it must look exactly like a folder that does not exist.
        new("GET /api/folders/{policies}", HttpMethod.Get, w => $"/api/folders/{w.PoliciesId}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.OK),

        new("POST /api/folders", HttpMethod.Post, _ => "/api/folders", _ => new CreateFolderRequest($"Matrix {Guid.NewGuid():N}", "matrix"),
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Created),

        new("GET /api/folders/{id}/permissions", HttpMethod.Get, w => $"/api/folders/{w.CircularsId}/permissions", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK),

        // Re-sends the seeded grants, so the Admin's "200" changes nothing for the other tests.
        new("PUT /api/folders/{id}/permissions", HttpMethod.Put, w => $"/api/folders/{w.CircularsId}/permissions",
            w => new SetPermissionsRequest([new GrantDto(w.Manager.User.Id, FolderAccessLevel.Write), new GrantDto(w.Viewer.User.Id, FolderAccessLevel.Read)]),
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.NoContent),

        new("GET /api/admin/users", HttpMethod.Get, _ => "/api/admin/users", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK),

        new("POST /api/admin/users", HttpMethod.Post, _ => "/api/admin/users",
            _ => new CreateUserRequest($"matrix-{Guid.NewGuid():N}@documind.test", "Matrix", TestSecrets.Password(), Role.Viewer, "QA", "en"),
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Created),

        // Setting the role the viewer already has is a no-op, so the Admin's "204" changes nothing.
        new("PUT /api/admin/users/{id}/role", HttpMethod.Put, w => $"/api/admin/users/{w.Viewer.User.Id}/role", _ => new ChangeRoleRequest(Role.Viewer),
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.NoContent),

        new("GET /api/admin/audit", HttpMethod.Get, _ => "/api/admin/audit", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK),

        new("GET /health", HttpMethod.Get, _ => "/health", _ => null,
            HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),
    ];

    public static TheoryData<string> EndpointNames() => new(Rows.Select(r => r.Name));

    [SqlServerTheory]
    [MemberData(nameof(EndpointNames))]
    public async Task Every_endpoint_answers_each_kind_of_caller_as_the_table_says(string name)
    {
        var row = Rows.Single(r => r.Name == name);

        var expected = new (string Caller, HttpStatusCode Status)[]
        {
            ("anonymous", row.Anonymous),
            ("viewer", row.Viewer),
            ("manager", row.Manager),
            ("admin", row.Admin),
        };

        foreach (var (caller, status) in expected)
        {
            var token = _world.TokenFor(caller);
            var response = await _world.Client.SendAsync(
                row.Method, row.Url(_world), row.Body(_world), token.Length == 0 ? null : token);

            response.StatusCode.ShouldBe(status, $"{caller} on {name}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    private static readonly string[] AnonymousByDesign =
    [
        "POST /api/auth/login",
        "POST /api/auth/refresh",
        "POST /api/auth/logout",
    ];

    private static string Normalise(string route) =>
        System.Text.RegularExpressions.Regex.Replace(route.TrimEnd('/'), @"\{(\w+):[^}]+\}", "{$1}")
            .Replace("{circulars}", "{id}", StringComparison.Ordinal)
            .Replace("{policies}", "{id}", StringComparison.Ordinal);

    [SqlServerFact]
    public void Every_real_route_has_a_row_in_the_table_or_is_on_the_explicit_anonymous_list()
    {
        // Enumerates the routes the running app really exposes, so a new endpoint without a row cannot stay green.
        var routes = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>()
            .Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } text && (text.StartsWith("/api", StringComparison.Ordinal) || text.StartsWith("/health", StringComparison.Ordinal)))
            .SelectMany(e =>
            {
                var methods = e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
                return methods.Select(m => $"{m} {Normalise(e.RoutePattern.RawText!)}");
            })
            .ToHashSet();
        var rows = Rows.Select(r => Normalise(r.Name)).ToHashSet();

        routes.Except(rows).Except(AnonymousByDesign).ShouldBeEmpty("an endpoint exists without a row in the access matrix");
        rows.Except(routes).ShouldBeEmpty("a matrix row names an endpoint that does not exist");
        AnonymousByDesign.Except(routes).ShouldBeEmpty();
    }

    [SqlServerTheory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task Every_admin_only_endpoint_refuses_non_admins_even_with_a_valid_body(string caller)
    {
        // The same requests as above, but this asserts the specific rule: no non-admin ever gets past an Admin policy.
        var adminOnly = Rows.Where(r => r.Viewer == HttpStatusCode.Forbidden);

        foreach (var row in adminOnly)
        {
            var response = await _world.Client.SendAsync(row.Method, row.Url(_world), row.Body(_world), _world.TokenFor(caller));

            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{caller} on {row.Name}");
        }
    }
}
