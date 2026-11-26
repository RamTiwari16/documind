using DocuMind.Api.Chats;
using DocuMind.Api.Folders;
using DocuMind.Api.Identity;
using DocuMind.Application.Chats;
using DocuMind.Application.Memories;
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
            await SeedDocumentsAsync();
            await SeedChatsAsync();
        }
    }

    /// <summary>Chats of every caller: ids to read and ask in (kept), and one per caller to delete (used up).</summary>
    private async Task SeedChatsAsync()
    {
        foreach (var caller in new[] { "viewer", "manager", "admin" })
        {
            foreach (var name in new[] { "read", "ask", "delete" })
            {
                var response = await _world.Client.PostAsync("/api/chats", new CreateChatRequest($"{caller} {name}"), _world.TokenFor(caller));
                response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
                _world.Chats.Add(caller, name, (await ApiClient.ReadAsync<Application.Chats.ChatSummary>(response)).Id);
            }
        }
    }

    /// <summary>A chat that belongs to somebody else than the caller: the Viewer meets the Manager's, everybody else the Viewer's.</summary>
    private static Guid SomebodyElsesChat(SeededWorld world, string caller) =>
        world.Chats.Peek(caller == "viewer" ? "manager" : "viewer", "read");

    /// <summary>A memory that belongs to somebody else than the caller: the Viewer meets the Manager's, everybody else the Viewer's.</summary>
    private static Guid SomebodyElsesMemory(SeededWorld world, string caller) =>
        world.Memories.Peek(caller == "viewer" ? "manager" : "viewer", "keep");

    /// <summary>
    /// One memory to keep and one to delete per caller, saved the way a user really saves one: the assistant is asked to remember it. Only
    /// the rows about memories ask for this (a user may keep 20, and every test method starts from a fresh <see cref="SeededWorld"/>).
    /// </summary>
    private async Task SeedMemoriesAsync()
    {
        try
        {
            foreach (var caller in new[] { "viewer", "manager", "admin" })
            {
                var token = _world.TokenFor(caller);
                foreach (var name in new[] { "keep", "delete" })
                {
                    var text = Words.Unique($"matrix {caller} {name}");
                    factory.AiClient.Script = (_, _) => FakeAiChatClient.Events(
                        FakeAiChatClient.Meta(), new AiTokenEvent("Noted."), new AiMemoryEvent(text), FakeAiChatClient.Done());
                    var response = await _world.Client.SendAsync(
                        HttpMethod.Post, $"/api/chats/{_world.Chats.Peek(caller, "ask")}/messages", new SendMessageRequest($"Remember that {text}"), token,
                        completion: HttpCompletionOption.ResponseHeadersRead);
                    response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                    await Sse.ReadAllAsync(response);

                    var mine = await ApiClient.ReadAsync<List<MemoryItem>>(await _world.Client.GetAsync("/api/me/memories", token));
                    _world.Memories.Add(caller, name, mine.Single(m => m.Text == text).Id);
                }
            }
        }
        finally
        {
            factory.AiClient.Reset();
        }
    }

    /// <summary>Ready documents for the rows above: one per read-only row, and four (one per caller) for each row that uses one up.</summary>
    private async Task SeedDocumentsAsync()
    {
        foreach (var (name, folder, count) in new[]
        {
            ("circulars", _world.CircularsId, 1), ("policies", _world.PoliciesId, 1),
            ("delete", _world.CircularsId, 4), ("delete-policies", _world.PoliciesId, 4),
            ("reprocess", _world.CircularsId, 4), ("reprocess-policies", _world.PoliciesId, 4),
        })
        {
            for (var i = 0; i < count; i++)
            {
                var document = await PdfUploads.UploadOkAsync(_world.Client, _world.Admin.Token, folder, $"{name}-{i}.pdf");
                await PdfUploads.MarkIngestedAsync(factory, document.Id);
                _world.Docs.Add(name, document.Id);
            }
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
        HttpStatusCode Admin,
        Func<SeededWorld, string, string>? UrlForCaller = null);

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

        // --- documents (M2). The seeded manager can write to Circulars and only read Policies; the viewer can only read Circulars.
        // Requests that use a document up (delete, reprocess) take a fresh one per caller from the pool.

        new("POST /api/folders/{circulars}/documents", HttpMethod.Post, w => $"/api/folders/{w.CircularsId}/documents", _ => PdfUploads.Form("matrix.pdf"),
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Created, HttpStatusCode.Created),

        new("POST /api/folders/{policies}/documents", HttpMethod.Post, w => $"/api/folders/{w.PoliciesId}/documents", _ => PdfUploads.Form("matrix.pdf"),
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.Created),

        new("GET /api/folders/{circulars}/documents", HttpMethod.Get, w => $"/api/folders/{w.CircularsId}/documents", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        new("GET /api/folders/{policies}/documents", HttpMethod.Get, w => $"/api/folders/{w.PoliciesId}/documents", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.OK),

        new("GET /api/documents/{id}", HttpMethod.Get, w => $"/api/documents/{w.Docs.Peek("circulars")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        new("GET /api/documents/{policies}", HttpMethod.Get, w => $"/api/documents/{w.Docs.Peek("policies")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.OK),

        new("DELETE /api/documents/{id}", HttpMethod.Delete, w => $"/api/documents/{w.Docs.Take("delete")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NoContent, HttpStatusCode.NoContent),

        new("DELETE /api/documents/{policies}", HttpMethod.Delete, w => $"/api/documents/{w.Docs.Take("delete-policies")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.NoContent),

        new("POST /api/documents/{id}/reprocess", HttpMethod.Post, w => $"/api/documents/{w.Docs.Take("reprocess")}/reprocess", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Accepted, HttpStatusCode.Accepted),

        new("POST /api/documents/{policies}/reprocess", HttpMethod.Post, w => $"/api/documents/{w.Docs.Take("reprocess-policies")}/reprocess", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.Accepted),

        // --- chat (M3). A chat is private: every role may use its OWN chats, and somebody else's chat (an Admin's view included) is a
        // 404, exactly like an id that does not exist. The URL depends on the caller, so each one meets a chat of their own.

        new("POST /api/chats", HttpMethod.Post, _ => "/api/chats", _ => new CreateChatRequest("Matrix chat"),
            HttpStatusCode.Unauthorized, HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.Created),

        new("GET /api/chats", HttpMethod.Get, _ => "/api/chats", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        new("GET /api/chats/{id}/messages", HttpMethod.Get, w => $"/api/chats/{w.Chats.Peek("manager", "read")}/messages", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK,
            UrlForCaller: (w, caller) => $"/api/chats/{w.Chats.Peek(caller, "read")}/messages"),

        new("GET /api/chats/{others}/messages", HttpMethod.Get, w => $"/api/chats/{SomebodyElsesChat(w, "viewer")}/messages", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound,
            UrlForCaller: (w, caller) => $"/api/chats/{SomebodyElsesChat(w, caller)}/messages"),

        new("POST /api/chats/{id}/messages", HttpMethod.Post, w => $"/api/chats/{w.Chats.Peek("manager", "ask")}/messages",
            _ => new SendMessageRequest("What is the notice period?"),
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK,
            UrlForCaller: (w, caller) => $"/api/chats/{w.Chats.Peek(caller, "ask")}/messages"),

        new("POST /api/chats/{others}/messages", HttpMethod.Post, w => $"/api/chats/{SomebodyElsesChat(w, "viewer")}/messages",
            _ => new SendMessageRequest("What is the notice period?"),
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound,
            UrlForCaller: (w, caller) => $"/api/chats/{SomebodyElsesChat(w, caller)}/messages"),

        new("DELETE /api/chats/{id}", HttpMethod.Delete, w => $"/api/chats/{w.Chats.Peek("manager", "delete")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.NoContent,
            UrlForCaller: (w, caller) => $"/api/chats/{w.Chats.Take(caller, "delete")}"),

        new("DELETE /api/chats/{others}", HttpMethod.Delete, w => $"/api/chats/{SomebodyElsesChat(w, "viewer")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound,
            UrlForCaller: (w, caller) => $"/api/chats/{SomebodyElsesChat(w, caller)}"),

        // --- memories (M5). Every role may list and delete its OWN memories; somebody else's memory (an Admin's included) is a 404,
        // exactly like an id that does not exist. There is no POST: memories are only created by the chat.

        new("GET /api/me/memories", HttpMethod.Get, _ => "/api/me/memories", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),

        new("DELETE /api/me/memories/{id}", HttpMethod.Delete, w => $"/api/me/memories/{w.Memories.Peek("manager", "keep")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.NoContent,
            UrlForCaller: (w, caller) => $"/api/me/memories/{w.Memories.Take(caller, "delete")}"),

        new("DELETE /api/me/memories/{others}", HttpMethod.Delete, w => $"/api/me/memories/{SomebodyElsesMemory(w, "viewer")}", _ => null,
            HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound,
            UrlForCaller: (w, caller) => $"/api/me/memories/{SomebodyElsesMemory(w, caller)}"),

        // --- the internal tool door (M6). It is for the AI service only: it needs the internal key AND a context token, never a user's
        // bearer token. So a signed-in user of ANY role who sends only their access token is a 401 (nothing about tools is revealed).
        // The role-by-tool table with real context tokens is in ToolEndpointTests.
        new("POST /internal/tools/{name}", HttpMethod.Post, _ => "/internal/tools/list_my_folders", _ => new { arguments = new { } },
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),

        new("POST /internal/tools/{name} (audit stats)", HttpMethod.Post, _ => "/internal/tools/get_audit_stats", _ => new { arguments = new { } },
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),

        new("GET /health", HttpMethod.Get, _ => "/health", _ => null,
            HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK),
    ];

    public static TheoryData<string> EndpointNames() => new(Rows.Select(r => r.Name));

    [SqlServerTheory]
    [MemberData(nameof(EndpointNames))]
    public async Task Every_endpoint_answers_each_kind_of_caller_as_the_table_says(string name)
    {
        var row = Rows.Single(r => r.Name == name);
        if (name.Contains("/api/me/memories", StringComparison.Ordinal))
        {
            await SeedMemoriesAsync();
        }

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
            var url = caller != "anonymous" && row.UrlForCaller is { } forCaller ? forCaller(_world, caller) : row.Url(_world);
            var response = await _world.Client.SendAsync(row.Method, url, row.Body(_world), token.Length == 0 ? null : token);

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
        System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(route, @" \(.*\)$", string.Empty).TrimEnd('/'), @"\{(\w+):[^}]+\}", "{$1}")
            .Replace("{circulars}", "{id}", StringComparison.Ordinal)
            .Replace("{policies}", "{id}", StringComparison.Ordinal)
            .Replace("{others}", "{id}", StringComparison.Ordinal);

    // A controller route template has no leading slash ("api/auth/login"), a mapped endpoint's has one: compare them alike.
    private static string RouteText(string raw) => "/" + raw.TrimStart('/');

    [SqlServerFact]
    public void Every_real_route_has_a_row_in_the_table_or_is_on_the_explicit_anonymous_list()
    {
        // Enumerates the routes the running app really exposes, so a new endpoint without a row cannot stay green.
        var routes = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>()
            .Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } text && (RouteText(text).StartsWith("/api", StringComparison.Ordinal) || RouteText(text).StartsWith("/internal", StringComparison.Ordinal) || RouteText(text).StartsWith("/health", StringComparison.Ordinal)))
            .SelectMany(e =>
            {
                var methods = e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
                return methods.Select(m => $"{m} {Normalise(RouteText(e.RoutePattern.RawText!))}");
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
        var adminOnly = Rows.Where(r => r.Viewer == HttpStatusCode.Forbidden && r.Manager == HttpStatusCode.Forbidden);

        foreach (var row in adminOnly)
        {
            var response = await _world.Client.SendAsync(row.Method, row.Url(_world), row.Body(_world), _world.TokenFor(caller));

            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{caller} on {row.Name}");
        }
    }
}
