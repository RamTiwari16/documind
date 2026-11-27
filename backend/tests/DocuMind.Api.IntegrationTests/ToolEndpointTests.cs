using System.Text;
using System.Text.Json;
using DocuMind.Api.Folders;
using DocuMind.Application.Audit;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Serilog.Events;
using static DocuMind.Api.IntegrationTests.Support.ContextTokenForge;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// <c>POST /internal/tools/{name}</c> over real HTTP and a real database (M6 plan N2 to N5, N7): the key and the context token, the answer
/// for every refusal, a fresh permission check on every call, results that show only what the caller may read, and one audit row per
/// call that holds no typed text.
/// </summary>
public class ToolEndpointTests(ChatApiFactory factory) : IClassFixture<ChatApiFactory>, IAsyncLifetime
{
    private const string Distinctive = "Zanzibarquokka";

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

    // --- helpers ---------------------------------------------------------------------------------------------------------------------

    private sealed record Caller(Guid UserId, string AccessToken, Guid ChatId);

    private async Task<Guid> NewChatAsync(string accessToken)
    {
        var response = await Client.PostAsync("/api/chats", new DocuMind.Api.Chats.CreateChatRequest(null), accessToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ApiClient.ReadAsync<DocuMind.Application.Chats.ChatSummary>(response)).Id;
    }

    private async Task<Caller> SeededAsync(string who)
    {
        var session = who switch { "viewer" => _world.Viewer, "manager" => _world.Manager, _ => _world.Admin };
        return new Caller(session.User.Id, session.Token, await NewChatAsync(session.Token));
    }

    private async Task<Caller> NewCallerAsync(Role role)
    {
        var password = TestSecrets.Password();
        var email = $"tool-{Guid.NewGuid():N}@documind.test";
        var user = await Client.CreateUserAsync(_world.Admin.Token, role, password, email);
        var login = await Client.LoginAsync(email, password);
        return new Caller(user.Id, login.AccessToken, await NewChatAsync(login.AccessToken));
    }

    private string TokenFor(Caller caller) => factory.Services.GetRequiredService<IContextTokens>().Issue(caller.UserId, caller.ChatId).Value;

    private sealed record ToolCall(HttpResponseMessage Response, string Body)
    {
        public HttpStatusCode Status => Response.StatusCode;

        public JsonElement Json => JsonDocument.Parse(Body).RootElement;

        public JsonElement Result => Json.GetProperty("result");
    }

    private async Task<ToolCall> CallAsync(
        string tool,
        object? arguments = null,
        string? token = null,
        string? key = null,
        string? rawBody = null,
        string? correlation = null,
        string? bearer = null)
    {
        var headers = new Dictionary<string, string>();
        if (key is not null)
        {
            headers["X-Internal-Api-Key"] = key;
        }

        if (token is not null)
        {
            headers["X-Context-Token"] = token;
        }

        if (correlation is not null)
        {
            headers["X-Correlation-Id"] = correlation;
        }

        object body = rawBody ?? (object)new { arguments = arguments ?? new { } };
        var response = await Client.SendAsync(HttpMethod.Post, $"/internal/tools/{tool}", body, bearer, headers: headers);
        return new ToolCall(response, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A call with the right key and the caller's own fresh token (a new token per call, so the per-token cap never gets in the way).</summary>
    private Task<ToolCall> AsAsync(Caller caller, string tool, object? arguments = null, string? correlation = null) =>
        CallAsync(tool, arguments, TokenFor(caller), factory.InternalApiKey, correlation: correlation);

    private async Task<List<AuditLogItem>> ToolAuditAsync(Guid chatId) =>
        (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await Client.GetAsync("/api/admin/audit?pageSize=200&action=tool.", _world.Admin.Token))).Items
        .Where(row => row.ResourceId == chatId.ToString()).OrderBy(row => row.OccurredAt).ToList();

    private async Task<Application.Documents.DocumentSummary> ReadyDocumentAsync(Guid folder, string name)
    {
        var document = await PdfUploads.UploadOkAsync(Client, _world.Admin.Token, folder, name);
        await PdfUploads.MarkIngestedAsync(factory, document.Id);
        return document;
    }

    // --- 401: the key and the token ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_valid_key_and_token_run_the_tool()
    {
        var caller = await SeededAsync("viewer");

        var call = await AsAsync(caller, "list_my_folders");

        call.Status.ShouldBe(HttpStatusCode.OK, call.Body);
        call.Json.GetProperty("status").GetString().ShouldBe("ok");
    }

    [SqlServerFact]
    public async Task Without_the_internal_key_the_answer_is_401()
    {
        var caller = await SeededAsync("viewer");

        (await CallAsync("list_my_folders", token: TokenFor(caller))).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerTheory]
    [InlineData("wrong")]
    [InlineData("")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task With_a_wrong_internal_key_the_answer_is_401(string key)
    {
        var caller = await SeededAsync("viewer");

        (await CallAsync("list_my_folders", token: TokenFor(caller), key: key)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task The_key_with_one_character_changed_is_refused()
    {
        var caller = await SeededAsync("viewer");
        var almost = factory.InternalApiKey[..^1] + (factory.InternalApiKey[^1] == '0' ? '1' : '0');

        (await CallAsync("list_my_folders", token: TokenFor(caller), key: almost)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task Without_a_context_token_or_with_a_bad_one_the_answer_is_401()
    {
        (await CallAsync("list_my_folders", key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync("list_my_folders", token: "garbage", key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync("list_my_folders", token: "a.b.c", key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task An_expired_token_is_refused()
    {
        var caller = await SeededAsync("viewer");
        var expired = Forge(factory.ToolsContextTokenKey, caller.UserId, caller.ChatId, DateTimeOffset.UtcNow.AddMinutes(-10), TimeSpan.FromSeconds(60));

        (await CallAsync("list_my_folders", token: expired, key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_token_signed_with_another_key_or_for_another_audience_is_refused()
    {
        var caller = await SeededAsync("viewer");
        var now = DateTimeOffset.UtcNow;

        var otherKey = Forge(TestSecrets.HexKey(), caller.UserId, caller.ChatId, now, TimeSpan.FromSeconds(60));
        var otherAudience = Forge(factory.ToolsContextTokenKey, caller.UserId, caller.ChatId, now, TimeSpan.FromSeconds(60), audience: "documind-api");
        var signedWithTheAccessTokenKey = Forge(factory.JwtSigningKey, caller.UserId, caller.ChatId, now, TimeSpan.FromSeconds(60));
        var tooLong = Forge(factory.ToolsContextTokenKey, caller.UserId, caller.ChatId, now, TimeSpan.FromMinutes(10));

        foreach (var token in new[] { otherKey, otherAudience, signedWithTheAccessTokenKey, tooLong })
        {
            (await CallAsync("list_my_folders", token: token, key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    [SqlServerFact]
    public async Task A_users_access_token_is_not_a_context_token_and_is_not_accepted_in_the_authorization_header_either()
    {
        var caller = await SeededAsync("viewer");

        (await CallAsync("list_my_folders", token: caller.AccessToken, key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync("list_my_folders", token: null, key: factory.InternalApiKey, bearer: caller.AccessToken)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync("list_my_folders", token: TokenFor(caller), key: null, bearer: caller.AccessToken)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_context_token_is_not_an_access_token_it_opens_no_other_endpoint()
    {
        var caller = await SeededAsync("admin");
        var contextToken = TokenFor(caller);

        (await Client.GetAsync("/api/me", contextToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Client.GetAsync("/api/admin/audit", contextToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Client.SendAsync(HttpMethod.Get, "/api/me", null, null, headers: new Dictionary<string, string> { ["X-Context-Token"] = contextToken, ["X-Internal-Api-Key"] = factory.InternalApiKey }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_token_for_a_user_that_does_not_exist_is_refused()
    {
        var ghost = new Caller(Guid.NewGuid(), string.Empty, (await SeededAsync("viewer")).ChatId);

        (await AsAsync(ghost, "list_my_folders")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_token_for_a_locked_user_is_refused_with_the_very_next_call()
    {
        var caller = await NewCallerAsync(Role.Viewer);
        (await AsAsync(caller, "list_my_folders")).Status.ShouldBe(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Users.Where(user => user.Id == caller.UserId)
                .ExecuteUpdateAsync(set => set.SetProperty(user => user.LockoutEnabled, true).SetProperty(user => user.LockoutEnd, DateTimeOffset.UtcNow.AddHours(1)));
        }

        (await AsAsync(caller, "list_my_folders")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_token_for_a_chat_that_belongs_to_somebody_else_or_does_not_exist_is_refused()
    {
        var viewer = await SeededAsync("viewer");
        var manager = await SeededAsync("manager");

        (await AsAsync(viewer with { ChatId = manager.ChatId }, "list_my_folders")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await AsAsync(viewer with { ChatId = Guid.NewGuid() }, "list_my_folders")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_chat_that_was_deleted_after_the_token_was_issued_is_refused()
    {
        var caller = await NewCallerAsync(Role.Viewer);
        var token = TokenFor(caller);
        (await Client.SendAsync(HttpMethod.Delete, $"/api/chats/{caller.ChatId}", null, caller.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await CallAsync("list_my_folders", token: token, key: factory.InternalApiKey)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_refused_caller_learns_nothing_about_tools_an_unknown_tool_without_a_key_is_401_not_403()
    {
        var caller = await SeededAsync("viewer");

        (await CallAsync("no_such_tool", token: TokenFor(caller))).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync("get_audit_stats", token: TokenFor(caller), key: "wrong")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // --- 403: unknown tools and tools outside the role --------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task An_unknown_tool_is_a_403_tool_not_allowed()
    {
        var caller = await SeededAsync("admin");

        var call = await AsAsync(caller, "delete_everything");

        call.Status.ShouldBe(HttpStatusCode.Forbidden);
        call.Json.GetProperty("code").GetString().ShouldBe("tool_not_allowed");
    }

    [SqlServerTheory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task A_viewer_and_a_manager_cannot_call_get_audit_stats_and_the_denial_is_audited(string who)
    {
        var caller = await SeededAsync(who);

        var call = await AsAsync(caller, "get_audit_stats");

        call.Status.ShouldBe(HttpStatusCode.Forbidden);
        call.Json.GetProperty("code").GetString().ShouldBe("tool_not_allowed");
        var row = (await ToolAuditAsync(caller.ChatId)).ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.denied");
        row.Outcome.ShouldBe(AuditOutcome.Denied);
        row.UserId.ShouldBe(caller.UserId);
        row.ToolCallsJson!.ShouldContain("get_audit_stats");
    }

    [SqlServerFact]
    public async Task The_answer_for_an_unknown_tool_and_for_a_tool_outside_the_role_is_identical()
    {
        var caller = await SeededAsync("viewer");

        var unknown = await AsAsync(caller, "no_such_tool");
        var outside = await AsAsync(caller, "get_audit_stats");

        unknown.Status.ShouldBe(outside.Status);
        unknown.Json.GetProperty("code").GetString().ShouldBe(outside.Json.GetProperty("code").GetString());
        unknown.Json.GetProperty("detail").GetString().ShouldBe(outside.Json.GetProperty("detail").GetString());
    }

    public static TheoryData<string, string, HttpStatusCode> RoleByTool
    {
        get
        {
            var data = new TheoryData<string, string, HttpStatusCode>();
            foreach (var who in new[] { "viewer", "manager", "admin" })
            {
                foreach (var tool in new[] { "list_my_folders", "search_files", "get_document_info", "summarize_document", "get_audit_stats" })
                {
                    data.Add(who, tool, tool == "get_audit_stats" && who != "admin" ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
                }
            }

            return data;
        }
    }

    private static object ArgumentsFor(string tool) => tool switch
    {
        "search_files" => new { nameQuery = "policy" },
        "get_document_info" or "summarize_document" => new { documentId = Guid.NewGuid() },
        _ => new { },
    };

    [SqlServerTheory]
    [MemberData(nameof(RoleByTool))]
    public async Task Every_tool_answers_every_role_as_the_table_says(string who, string tool, HttpStatusCode expected)
    {
        var caller = await SeededAsync(who);

        var call = await AsAsync(caller, tool, ArgumentsFor(tool));

        call.Status.ShouldBe(expected, call.Body);
    }

    [SqlServerFact]
    public async Task The_role_comes_from_the_database_not_from_the_token_a_promotion_and_a_demotion_apply_to_the_very_next_call()
    {
        var caller = await NewCallerAsync(Role.Viewer);
        var token = TokenFor(caller);
        (await CallAsync("get_audit_stats", token: token, key: factory.InternalApiKey, rawBody: "{}")).Status.ShouldBe(HttpStatusCode.Forbidden);

        (await Client.PutAsync($"/api/admin/users/{caller.UserId}/role", new { role = "Admin" }, _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync("get_audit_stats", token: token, key: factory.InternalApiKey, rawBody: "{}")).Status.ShouldBe(HttpStatusCode.OK);

        (await Client.PutAsync($"/api/admin/users/{caller.UserId}/role", new { role = "Viewer" }, _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync("get_audit_stats", token: token, key: factory.InternalApiKey, rawBody: "{}")).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    // --- 422: arguments -----------------------------------------------------------------------------------------------------------------

    [SqlServerTheory]
    [InlineData("search_files", """{"arguments":{}}""")]
    [InlineData("search_files", """{"arguments":{"nameQuery":""}}""")]
    [InlineData("search_files", """{"arguments":{"nameQuery":5}}""")]
    [InlineData("search_files", """{"arguments":{"nameQuery":"a","folderId":"nope"}}""")]
    [InlineData("search_files", """{"arguments":{"nameQuery":"a","other":1}}""")]
    [InlineData("get_document_info", """{"arguments":{"documentId":"nope"}}""")]
    [InlineData("get_document_info", """{"arguments":{}}""")]
    [InlineData("summarize_document", """{"arguments":{"documentId":"00000000-0000-0000-0000-000000000000"}}""")]
    [InlineData("list_my_folders", """{"arguments":{"x":1}}""")]
    [InlineData("list_my_folders", """{"arguments":[1]}""")]
    [InlineData("list_my_folders", """{"nothing":{}}""")]
    [InlineData("list_my_folders", "not json at all")]
    public async Task Arguments_that_fail_validation_are_a_422_invalid_arguments(string tool, string body)
    {
        var caller = await SeededAsync("viewer");

        var call = await CallAsync(tool, token: TokenFor(caller), key: factory.InternalApiKey, rawBody: body);

        call.Status.ShouldBe((HttpStatusCode)422, call.Body);
        call.Json.GetProperty("code").GetString().ShouldBe("invalid_arguments");
    }

    [SqlServerTheory]
    [InlineData("0001-01-01", null)]
    [InlineData("0001-01-05", null)]
    [InlineData(null, "9999-12-31")]
    public async Task A_date_at_the_edge_of_what_a_date_can_be_is_a_422_not_a_server_error(string? to, string? from)
    {
        var admin = await SeededAsync("admin");

        var call = await AsAsync(admin, "get_audit_stats", new Dictionary<string, string?> { ["to"] = to, ["from"] = from }.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value));

        call.Status.ShouldBe((HttpStatusCode)422, call.Body);
        call.Json.GetProperty("code").GetString().ShouldBe("invalid_arguments");
    }

    [SqlServerFact]
    public async Task A_name_query_over_100_characters_and_an_audit_range_over_90_days_are_422()
    {
        var admin = await SeededAsync("admin");

        (await AsAsync(admin, "search_files", new { nameQuery = new string('a', 101) })).Status.ShouldBe((HttpStatusCode)422);
        (await AsAsync(admin, "get_audit_stats", new { from = "2026-01-01", to = "2026-11-01" })).Status.ShouldBe((HttpStatusCode)422);
        (await AsAsync(admin, "get_audit_stats", new { from = "yesterday-ish" })).Status.ShouldBe((HttpStatusCode)422);
    }

    [SqlServerFact]
    public async Task A_body_larger_than_four_kilobytes_is_a_413_and_nothing_runs()
    {
        var caller = await SeededAsync("viewer");
        var body = $$$"""{"arguments":{"nameQuery":"{{{new string('a', 5000)}}}"}}""";

        var call = await CallAsync("search_files", token: TokenFor(caller), key: factory.InternalApiKey, rawBody: body);

        call.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await ToolAuditAsync(caller.ChatId)).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task A_rejected_call_is_audited_as_failed_without_the_typed_text()
    {
        var caller = await SeededAsync("viewer");

        await CallAsync("search_files", token: TokenFor(caller), key: factory.InternalApiKey, rawBody: $$$"""{"arguments":{"nameQuery":"{{{Distinctive}}}","{{{Distinctive}}}":1}}""");

        var row = (await ToolAuditAsync(caller.ChatId)).ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.failed");
        row.Outcome.ShouldBe(AuditOutcome.Failure);
        JsonSerializer.Serialize(row, ApiClient.Json).ShouldNotContain(Distinctive);
    }

    // --- 429: the cap per token ---------------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task The_sixth_call_with_one_token_is_a_429_tool_call_limit_and_a_new_token_starts_again()
    {
        var caller = await SeededAsync("viewer");
        var token = TokenFor(caller);
        for (var i = 0; i < 5; i++)
        {
            (await CallAsync("list_my_folders", token: token, key: factory.InternalApiKey, rawBody: "{}")).Status.ShouldBe(HttpStatusCode.OK, $"call {i + 1}");
        }

        var sixth = await CallAsync("list_my_folders", token: token, key: factory.InternalApiKey, rawBody: "{}");

        sixth.Status.ShouldBe(HttpStatusCode.TooManyRequests);
        sixth.Json.GetProperty("code").GetString().ShouldBe("tool_call_limit");
        (await ToolAuditAsync(caller.ChatId)).Last().Action.ShouldBe("tool.denied");
        (await AsAsync(caller, "list_my_folders")).Status.ShouldBe(HttpStatusCode.OK);
    }

    // --- N4 and N7: what each tool shows -------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task list_my_folders_shows_exactly_the_folders_the_caller_may_read_with_their_write_flag()
    {
        var viewer = await SeededAsync("viewer");
        var manager = await SeededAsync("manager");

        var viewerFolders = (await AsAsync(viewer, "list_my_folders")).Result;
        var managerFolders = (await AsAsync(manager, "list_my_folders")).Result;

        viewerFolders.GetProperty("folders").EnumerateArray().Select(f => (f.GetProperty("name").GetString(), f.GetProperty("canWrite").GetBoolean()))
            .ShouldBe([("Public Circulars", false)]);
        managerFolders.GetProperty("folders").EnumerateArray().Select(f => (f.GetProperty("name").GetString(), f.GetProperty("canWrite").GetBoolean()))
            .ShouldBe([("Internal Policies", false), ("Public Circulars", true)], ignoreOrder: true);
        viewerFolders.GetProperty("total").GetInt32().ShouldBe(1);
        viewerFolders.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        viewerFolders.GetProperty("folders")[0].EnumerateObject().Select(p => p.Name).ShouldBe(["id", "name", "canWrite"], ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task search_files_shows_only_documents_in_folders_the_caller_may_read()
    {
        var word = Words.Unique("leave").Replace(" ", string.Empty, StringComparison.Ordinal);
        var open = await ReadyDocumentAsync(_world.CircularsId, $"{word} open.pdf");
        var closed = await ReadyDocumentAsync(_world.PoliciesId, $"{word} closed.pdf");
        var viewer = await SeededAsync("viewer");
        var admin = await SeededAsync("admin");

        var viewerHits = (await AsAsync(viewer, "search_files", new { nameQuery = word })).Result;
        var adminHits = (await AsAsync(admin, "search_files", new { nameQuery = word })).Result;

        viewerHits.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("documentId").GetGuid()).ShouldBe([open.Id]);
        viewerHits.GetProperty("total").GetInt32().ShouldBe(1);
        adminHits.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("documentId").GetGuid()).ShouldBe([open.Id, closed.Id], ignoreOrder: true);
        viewerHits.GetProperty("files")[0].EnumerateObject().Select(p => p.Name)
            .ShouldBe(["documentId", "fileName", "folderId", "folderName", "status"], ignoreOrder: true);
        viewerHits.GetProperty("files")[0].GetProperty("folderName").GetString().ShouldBe("Public Circulars");
    }

    [SqlServerFact]
    public async Task A_folder_filter_for_a_folder_the_caller_cannot_read_gives_exactly_the_answer_of_a_folder_that_does_not_exist()
    {
        var word = Words.Unique("secret").Replace(" ", string.Empty, StringComparison.Ordinal);
        await ReadyDocumentAsync(_world.PoliciesId, $"{word}.pdf");
        var viewer = await SeededAsync("viewer");

        var unreadable = await AsAsync(viewer, "search_files", new { nameQuery = word, folderId = _world.PoliciesId });
        var missing = await AsAsync(viewer, "search_files", new { nameQuery = word, folderId = Guid.NewGuid() });

        unreadable.Status.ShouldBe(HttpStatusCode.OK);
        unreadable.Result.GetRawText().ShouldBe(missing.Result.GetRawText());
        unreadable.Result.GetProperty("total").GetInt32().ShouldBe(0);
    }

    [SqlServerFact]
    public async Task A_percent_sign_and_an_underscore_in_the_name_query_are_plain_characters()
    {
        var word = Words.Unique("lit").Replace(" ", string.Empty, StringComparison.Ordinal);
        var percent = await ReadyDocumentAsync(_world.CircularsId, $"{word}50%off.pdf");
        await ReadyDocumentAsync(_world.CircularsId, $"{word}500off.pdf");
        var underscore = await ReadyDocumentAsync(_world.CircularsId, $"{word}a_b.pdf");
        await ReadyDocumentAsync(_world.CircularsId, $"{word}aXb.pdf");
        var viewer = await SeededAsync("viewer");

        var byPercent = await AsAsync(viewer, "search_files", new { nameQuery = $"{word}50%" });
        var byUnderscore = await AsAsync(viewer, "search_files", new { nameQuery = $"{word}a_b" });
        var wildcardOnly = await AsAsync(viewer, "search_files", new { nameQuery = "%" });

        byPercent.Result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("documentId").GetGuid()).ShouldBe([percent.Id]);
        byUnderscore.Result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("documentId").GetGuid()).ShouldBe([underscore.Id]);
        wildcardOnly.Result.GetProperty("files").EnumerateArray()
            .ShouldAllBe(f => f.GetProperty("fileName").GetString()!.Contains('%', StringComparison.Ordinal), "a lone % matches only names that contain a percent sign");
    }

    [SqlServerFact]
    public async Task An_opening_bracket_in_the_name_query_is_a_plain_character_and_not_a_character_class()
    {
        var word = Words.Unique("brk").Replace(" ", string.Empty, StringComparison.Ordinal);
        var literal = await ReadyDocumentAsync(_world.CircularsId, $"{word}[a].pdf");
        await ReadyDocumentAsync(_world.CircularsId, $"{word}a.pdf");
        var viewer = await SeededAsync("viewer");

        var byClass = await AsAsync(viewer, "search_files", new { nameQuery = $"{word}[a]" });
        var lone = await AsAsync(viewer, "search_files", new { nameQuery = $"{word}[" });

        byClass.Result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("documentId").GetGuid()).ShouldBe([literal.Id]);
        lone.Result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("documentId").GetGuid()).ShouldBe([literal.Id]);
    }

    [SqlServerFact]
    public async Task The_name_match_ignores_case_and_a_search_returns_at_most_ten_files_and_says_so()
    {
        var word = Words.Unique("many").Replace(" ", string.Empty, StringComparison.Ordinal);
        for (var i = 0; i < 12; i++)
        {
            await ReadyDocumentAsync(_world.CircularsId, $"{word} {i:00}.pdf");
        }

        var viewer = await SeededAsync("viewer");
        var hits = (await AsAsync(viewer, "search_files", new { nameQuery = word.ToUpperInvariant() })).Result;

        hits.GetProperty("files").GetArrayLength().ShouldBe(10);
        hits.GetProperty("total").GetInt32().ShouldBe(12);
        hits.GetProperty("truncated").GetBoolean().ShouldBeTrue();
    }

    [SqlServerFact]
    public async Task get_document_info_shows_the_metadata_of_a_readable_document_and_nothing_secret()
    {
        var document = await ReadyDocumentAsync(_world.CircularsId, $"{Words.Unique("info").Replace(" ", string.Empty, StringComparison.Ordinal)}.pdf");
        var viewer = await SeededAsync("viewer");

        var call = await AsAsync(viewer, "get_document_info", new { documentId = document.Id });

        call.Status.ShouldBe(HttpStatusCode.OK);
        call.Result.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["found", "documentId", "fileName", "folderId", "folderName", "status", "sizeBytes", "chunkCount", "uploadedAt"], ignoreOrder: true);
        call.Result.GetProperty("found").GetBoolean().ShouldBeTrue();
        call.Result.GetProperty("documentId").GetGuid().ShouldBe(document.Id);
        call.Result.GetProperty("status").GetString().ShouldBe("Ready");
        call.Result.GetProperty("chunkCount").GetInt32().ShouldBe(6);
        call.Result.GetProperty("folderId").GetGuid().ShouldBe(_world.CircularsId);
        call.Body.ShouldNotContain("storagePath", Case.Insensitive);
        call.Body.ShouldNotContain("uploadedBy", Case.Insensitive);
        call.Body.ShouldNotContain("contentHash", Case.Insensitive);
        call.Body.ShouldNotContain("@documind", Case.Insensitive);
    }

    [SqlServerFact]
    public async Task get_document_info_and_summarize_document_answer_an_unreadable_document_exactly_like_a_missing_one()
    {
        var hidden = await ReadyDocumentAsync(_world.PoliciesId, $"{Words.Unique("hid").Replace(" ", string.Empty, StringComparison.Ordinal)}.pdf");
        var viewer = await SeededAsync("viewer");

        foreach (var tool in new[] { "get_document_info", "summarize_document" })
        {
            var unreadable = await AsAsync(viewer, tool, new { documentId = hidden.Id });
            var missing = await AsAsync(viewer, tool, new { documentId = Guid.NewGuid() });

            unreadable.Status.ShouldBe(HttpStatusCode.OK);
            unreadable.Body.ShouldBe(missing.Body, tool);
            unreadable.Result.GetRawText().ShouldBe("""{"found":false}""");
        }
    }

    [SqlServerFact]
    public async Task summarize_document_authorises_and_resolves_the_document_and_says_whether_it_is_ready()
    {
        var ready = await ReadyDocumentAsync(_world.CircularsId, $"{Words.Unique("sum").Replace(" ", string.Empty, StringComparison.Ordinal)}.pdf");
        var pending = await PdfUploads.UploadOkAsync(Client, _world.Admin.Token, _world.CircularsId, $"{Words.Unique("pend").Replace(" ", string.Empty, StringComparison.Ordinal)}.pdf");
        var viewer = await SeededAsync("viewer");

        var readyCall = await AsAsync(viewer, "summarize_document", new { documentId = ready.Id });
        var pendingCall = await AsAsync(viewer, "summarize_document", new { documentId = pending.Id });

        readyCall.Result.EnumerateObject().Select(p => p.Name).ShouldBe(["found", "ready", "documentId", "fileName", "folderId"], ignoreOrder: true);
        readyCall.Result.GetProperty("ready").GetBoolean().ShouldBeTrue();
        readyCall.Result.GetProperty("folderId").GetGuid().ShouldBe(_world.CircularsId);
        pendingCall.Result.GetProperty("found").GetBoolean().ShouldBeTrue();
        pendingCall.Result.GetProperty("ready").GetBoolean().ShouldBeFalse();
    }

    [SqlServerFact]
    public async Task Taking_a_folder_grant_away_takes_effect_on_the_next_call_with_the_same_token()
    {
        var caller = await NewCallerAsync(Role.Viewer);
        var folder = await ApiClient.ReadAsync<Application.Folders.FolderSummary>(
            await Client.PostAsync("/api/folders", new CreateFolderRequest($"Revoke {Guid.NewGuid():N}", null), _world.Admin.Token));
        (await Client.PutAsync($"/api/folders/{folder.Id}/permissions", new SetPermissionsRequest([new GrantDto(caller.UserId, FolderAccessLevel.Read)]), _world.Admin.Token))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var word = Words.Unique("grant").Replace(" ", string.Empty, StringComparison.Ordinal);
        var document = await ReadyDocumentAsync(folder.Id, $"{word}.pdf");
        var token = TokenFor(caller);

        var before = await CallAsync("search_files", new { nameQuery = word }, token, factory.InternalApiKey);
        var infoBefore = await CallAsync("get_document_info", new { documentId = document.Id }, token, factory.InternalApiKey);
        (await Client.PutAsync($"/api/folders/{folder.Id}/permissions", new SetPermissionsRequest([]), _world.Admin.Token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var after = await CallAsync("search_files", new { nameQuery = word }, token, factory.InternalApiKey);
        var infoAfter = await CallAsync("get_document_info", new { documentId = document.Id }, token, factory.InternalApiKey);
        var foldersAfter = await CallAsync("list_my_folders", null, token, factory.InternalApiKey);

        before.Result.GetProperty("total").GetInt32().ShouldBe(1);
        infoBefore.Result.GetProperty("found").GetBoolean().ShouldBeTrue();
        after.Result.GetProperty("total").GetInt32().ShouldBe(0);
        infoAfter.Result.GetRawText().ShouldBe("""{"found":false}""");
        foldersAfter.Result.GetProperty("folders").EnumerateArray().Select(f => f.GetProperty("id").GetGuid()).ShouldNotContain(folder.Id);
    }

    // --- N3: the Admin's aggregates ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task An_admin_gets_aggregates_with_no_user_no_id_and_no_text_in_them()
    {
        var admin = await SeededAsync("admin");
        await AsAsync(admin, "list_my_folders"); // at least one tool row in range

        var call = await AsAsync(admin, "get_audit_stats");

        call.Status.ShouldBe(HttpStatusCode.OK, call.Body);
        call.Result.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["from", "to", "turns", "tokensIn", "tokensOut", "avgLatencyMs", "topFlags", "toolCalls", "logins"], ignoreOrder: true);
        call.Result.GetProperty("turns").EnumerateObject().Select(p => p.Name)
            .ShouldBe(["answered", "refused", "noRelevantChunks", "failed", "blocked"], ignoreOrder: true);
        call.Result.GetProperty("toolCalls").GetProperty("total").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        call.Result.GetProperty("toolCalls").GetProperty("byTool").GetProperty("list_my_folders").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        call.Result.GetProperty("logins").GetProperty("succeeded").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        call.Result.GetProperty("topFlags").GetArrayLength().ShouldBeLessThanOrEqualTo(10);
        foreach (var id in new[] { admin.UserId, _world.Viewer.User.Id, _world.Manager.User.Id, admin.ChatId })
        {
            call.Body.ShouldNotContain(id.ToString(), Case.Insensitive);
        }

        call.Body.ShouldNotContain("@documind", Case.Insensitive);
    }

    [SqlServerFact]
    public async Task The_audit_range_defaults_to_the_last_seven_days_and_an_explicit_range_is_echoed()
    {
        var admin = await SeededAsync("admin");

        var byDefault = (await AsAsync(admin, "get_audit_stats")).Result;
        var explicitRange = (await AsAsync(admin, "get_audit_stats", new { from = "2026-10-01", to = "2026-10-15" })).Result;

        (byDefault.GetProperty("to").GetDateTimeOffset() - byDefault.GetProperty("from").GetDateTimeOffset()).ShouldBe(TimeSpan.FromDays(7), TimeSpan.FromSeconds(1));
        explicitRange.GetProperty("from").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));
        explicitRange.GetProperty("to").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero));
    }

    // --- N5: one audit row per call ---------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Every_call_writes_one_audit_row_with_tool_outcome_duration_and_the_correlation_id()
    {
        var caller = await SeededAsync("viewer");
        var correlation = $"corr-{Guid.NewGuid():N}"[..20];

        await AsAsync(caller, "list_my_folders", correlation: correlation);

        var row = (await ToolAuditAsync(caller.ChatId)).ShouldHaveSingleItem();
        row.Action.ShouldBe("tool.called");
        row.Outcome.ShouldBe(AuditOutcome.Success);
        row.UserId.ShouldBe(caller.UserId);
        row.ResourceType.ShouldBe("Chat");
        row.CorrelationId.ShouldBe(correlation);
        row.Details.ShouldBe("tool=list_my_folders");
        var call = JsonDocument.Parse(row.ToolCallsJson!).RootElement.EnumerateArray().Single();
        call.GetProperty("tool").GetString().ShouldBe("list_my_folders");
        call.GetProperty("outcome").GetString().ShouldBe("ok");
        call.GetProperty("ms").GetInt64().ShouldBeGreaterThanOrEqualTo(0);
    }

    [SqlServerFact]
    public async Task A_correlation_id_of_64_plain_characters_is_kept_end_to_end_on_the_internal_route()
    {
        var caller = await SeededAsync("viewer");
        var correlation = new string('a', 20) + "-._" + new string('Z', 20) + new string('9', 21);
        correlation.Length.ShouldBe(64);

        var call = await AsAsync(caller, "list_my_folders", correlation: correlation);

        call.Response.Headers.GetValues("X-Correlation-Id").ShouldBe([correlation]);
        (await ToolAuditAsync(caller.ChatId)).ShouldHaveSingleItem().CorrelationId.ShouldBe(correlation);
    }

    [SqlServerFact]
    public async Task A_user_with_two_roles_is_not_active_for_the_tool_endpoint_it_fails_closed()
    {
        var caller = await NewCallerAsync(Role.Viewer);
        (await AsAsync(caller, "list_my_folders")).Status.ShouldBe(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = caller.UserId, RoleId = RoleIds.For(Role.Admin) });
            await db.SaveChangesAsync();
        }

        (await AsAsync(caller, "list_my_folders")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await AsAsync(caller, "get_audit_stats")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_search_for_a_distinctive_word_leaves_that_word_nowhere_in_the_audit_row_only_its_length()
    {
        var caller = await SeededAsync("viewer");

        await AsAsync(caller, "search_files", new { nameQuery = Distinctive });

        var row = (await ToolAuditAsync(caller.ChatId)).ShouldHaveSingleItem();
        JsonSerializer.Serialize(row, ApiClient.Json).ShouldNotContain(Distinctive, Case.Insensitive);
        JsonDocument.Parse(row.ToolCallsJson!).RootElement[0].GetProperty("args").GetProperty("nameQuery").GetInt32().ShouldBe(Distinctive.Length);
    }

    [SqlServerFact]
    public async Task An_id_argument_is_recorded_in_the_audit_row()
    {
        var caller = await SeededAsync("viewer");
        var documentId = Guid.NewGuid();

        await AsAsync(caller, "get_document_info", new { documentId });

        (await ToolAuditAsync(caller.ChatId)).Single().ToolCallsJson!.ShouldContain(documentId.ToString());
    }

    [SqlServerFact]
    public async Task Two_calls_leave_two_rows_in_order()
    {
        var caller = await SeededAsync("viewer");

        await AsAsync(caller, "list_my_folders");
        await AsAsync(caller, "get_audit_stats");

        (await ToolAuditAsync(caller.ChatId)).Select(row => row.Action).ShouldBe(["tool.called", "tool.denied"]);
    }

    // --- the key and the token stay secret ----------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Neither_the_key_nor_the_token_appears_in_a_response_a_log_line_or_an_audit_row()
    {
        var caller = await SeededAsync("viewer");
        var token = TokenFor(caller);
        var from = factory.Sink.Events.Count;

        var calls = new[]
        {
            await CallAsync("list_my_folders", token: token, key: factory.InternalApiKey, rawBody: "{}"),
            await CallAsync("get_audit_stats", token: token, key: factory.InternalApiKey, rawBody: "{}"),
            await CallAsync("list_my_folders", token: token, key: "wrong-key", rawBody: "{}"),
            await CallAsync("search_files", token: token, key: factory.InternalApiKey, rawBody: "{}"),
        };

        foreach (var call in calls)
        {
            call.Body.ShouldNotContain(token);
            call.Body.ShouldNotContain(factory.InternalApiKey);
            call.Response.Headers.SelectMany(h => h.Value).ShouldAllBe(value => !value.Contains(token, StringComparison.Ordinal) && !value.Contains(factory.InternalApiKey, StringComparison.Ordinal));
        }

        var logs = factory.Sink.Events.Skip(from).Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture) + string.Concat(e.Properties.Values.Select(v => v.ToString()))).ToList();
        logs.ShouldAllBe(line => !line.Contains(token, StringComparison.Ordinal) && !line.Contains(factory.InternalApiKey, StringComparison.Ordinal));
        factory.Sink.Events.Skip(from).Where(e => e.Level >= LogEventLevel.Error).ShouldBeEmpty("a refused tool call is not a server error");
        JsonSerializer.Serialize(await ToolAuditAsync(caller.ChatId), ApiClient.Json).ShouldNotContain(token);
    }

    [SqlServerFact]
    public async Task The_internal_route_does_not_answer_a_get_and_never_sets_a_cookie()
    {
        var caller = await SeededAsync("viewer");
        var headers = new Dictionary<string, string> { ["X-Internal-Api-Key"] = factory.InternalApiKey, ["X-Context-Token"] = TokenFor(caller) };

        var get = await Client.SendAsync(HttpMethod.Get, "/internal/tools/list_my_folders", null, null, headers: headers);

        get.StatusCode.ShouldNotBe(HttpStatusCode.OK);
        (await Client.PostAsync("/internal/tools/list_my_folders", new { arguments = new { } }, null)).Headers.Contains("Set-Cookie").ShouldBeFalse();
    }
}
