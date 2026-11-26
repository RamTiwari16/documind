using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Tools;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Tools;

/// <summary>
/// The tool endpoint's use case (M6 plan N2, N3, N5): who may call which tool (the role comes from the caller the database gave, never
/// from the model), the answer for each refusal, the per-token cap, the 10 second limit, and exactly one audit row per call that records
/// the tool, the outcome, the duration and the SHAPE of the arguments, never the text that was typed.
/// </summary>
public class ExecuteToolCommandHandlerTests
{
    private const string Distinctive = "Zanzibarquokka";

    private static List<string> Texts(ToolsWorld w) =>
        w.Audit.Entries.SelectMany(e => new[] { e.Details, e.ResourceId, e.ResourceType, e.Ai?.ToolCallsJson, e.Ai?.GuardrailFlags }).Where(t => t is not null).Select(t => t!).ToList();

    // --- the happy path and what it leaves behind --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_viewer_can_list_their_folders_and_the_call_is_audited_as_called()
    {
        var w = new ToolsWorld(Role.Viewer);

        var result = await w.RunAsync("list_my_folders");

        result.IsSuccess.ShouldBeTrue();
        var folders = result.Value.Result.ShouldBeOfType<ListMyFoldersResult>();
        folders.Folders.ShouldHaveSingleItem().Name.ShouldBe("Public Circulars");
        var entry = w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ToolCalled);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(w.UserId);
        entry.ResourceType.ShouldBe("Chat");
        entry.ResourceId.ShouldBe(w.ChatId.ToString());
        w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task The_audit_action_names_are_the_ones_of_the_plan()
    {
        AuditActions.ToolCalled.ShouldBe("tool.called");
        AuditActions.ToolDenied.ShouldBe("tool.denied");
        AuditActions.ToolFailed.ShouldBe("tool.failed");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_audit_row_of_a_call_holds_tool_outcome_duration_and_the_argument_shape()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Documents.SearchAsync(w.UserId, Role.Viewer, Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSearchPage([], 0));

        var result = await w.RunAsync("search_files", $$"""{"nameQuery":"{{Distinctive}}"}""");

        result.IsSuccess.ShouldBeTrue();
        var calls = JsonDocument.Parse(w.Audit.Entries.Single().Ai!.ToolCallsJson!).RootElement.EnumerateArray().Single();
        calls.GetProperty("tool").GetString().ShouldBe("search_files");
        calls.GetProperty("outcome").GetString().ShouldBe("ok");
        calls.GetProperty("ms").GetInt64().ShouldBeGreaterThanOrEqualTo(0);
        calls.GetProperty("args").GetProperty("nameQuery").GetInt32().ShouldBe(Distinctive.Length);
    }

    [Fact]
    public async Task A_distinctive_search_word_is_found_nowhere_in_the_audit_row()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Documents.SearchAsync(w.UserId, Role.Viewer, Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSearchPage([], 0));

        await w.RunAsync("search_files", $$"""{"nameQuery":"{{Distinctive}}"}""");

        Texts(w).ShouldAllBe(text => !text.Contains(Distinctive, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_id_argument_is_kept_in_the_audit_row()
    {
        var w = new ToolsWorld(Role.Viewer);
        var document = Guid.NewGuid();
        w.Documents.FindAsync(w.UserId, Role.Viewer, document, Arg.Any<CancellationToken>()).Returns((ReadableDocument?)null);

        await w.RunAsync("get_document_info", $$"""{"documentId":"{{document}}"}""");

        w.Audit.Entries.Single().Ai!.ToolCallsJson!.ShouldContain(document.ToString());
    }

    // --- 403: unknown tool, tool outside the role --------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_unknown_tool_is_refused_as_not_allowed_and_audited_as_denied_without_the_typed_name()
    {
        var w = new ToolsWorld(Role.Admin);

        var result = await w.RunAsync($"delete_{Distinctive}");

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("tool_not_allowed");
        var entry = w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ToolDenied);
        entry.Outcome.ShouldBe(AuditOutcome.Denied);
        Texts(w).ShouldAllBe(text => !text.Contains(Distinctive, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Manager)]
    public async Task A_viewer_and_a_manager_cannot_call_get_audit_stats_it_is_denied_audited_and_never_run(Role role)
    {
        var w = new ToolsWorld(role);

        var result = await w.RunAsync("get_audit_stats");

        result.Error.Code.ShouldBe("tool_not_allowed");
        var entry = w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ToolDenied);
        entry.Outcome.ShouldBe(AuditOutcome.Denied);
        entry.UserId.ShouldBe(w.UserId);
        entry.Ai!.ToolCallsJson.ShouldNotBeNull().ShouldContain("get_audit_stats");
        await w.AuditStats.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
    }

    [Fact]
    public async Task The_answer_for_an_unknown_tool_and_for_a_tool_outside_the_role_is_the_same()
    {
        var w = new ToolsWorld(Role.Viewer);

        var unknown = await w.RunAsync("no_such_tool");
        var outside = await w.RunAsync("get_audit_stats");

        unknown.Error.ShouldBe(outside.Error);
    }

    [Fact]
    public async Task An_admin_gets_the_audit_statistics()
    {
        var w = new ToolsWorld(Role.Admin);
        var stats = new AuditStatistics(w.Clock.UtcNow.AddDays(-7), w.Clock.UtcNow, new TurnCounts(1, 0, 0, 0, 0), 10, 20, 30, [], new ToolCallCounts(0, new Dictionary<string, int>()), new LoginCounts(0, 0));
        w.AuditStats.GetAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(stats);

        var result = await w.RunAsync("get_audit_stats");

        var returned = result.Value.Result.ShouldBeOfType<AuditStatistics>();
        returned.Turns.ShouldBe(stats.Turns);
        returned.Logins.ShouldBe(stats.Logins);
        returned.From.ShouldBe(stats.From);
        w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ToolCalled);
    }

    [Fact]
    public async Task A_caller_who_is_not_signed_in_gets_the_pipelines_refusal_and_nothing_runs()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.CurrentUser.UserId = null;

        var result = await w.RunAsync("list_my_folders");

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(CommonErrors.NotSignedIn);
        await w.Folders.DidNotReceiveWithAnyArgs().ListReadableAsync(default, default, default);
    }

    // --- 422: arguments -----------------------------------------------------------------------------------------------------------------------

    public static TheoryData<string, string?> BadArguments => new()
    {
        { "search_files", null },
        { "search_files", "{}" },
        { "search_files", """{"nameQuery":""}""" },
        { "search_files", """{"nameQuery":"   "}""" },
        { "search_files", """{"nameQuery":5}""" },
        { "search_files", """{"nameQuery":null}""" },
        { "search_files", $$"""{"nameQuery":"{{new string('a', 101)}}"}""" },
        { "search_files", """{"nameQuery":"a","folderId":"not-a-guid"}""" },
        { "search_files", """{"nameQuery":"a","folderId":42}""" },
        { "search_files", """{"nameQuery":"a","extra":"x"}""" },
        { "search_files", """{"nameQuery":"a","nameQuery":"b"}""" },
        { "search_files", """["a"]""" },
        { "search_files", "\"a\"" },
        { "get_document_info", null },
        { "get_document_info", "{}" },
        { "get_document_info", """{"documentId":"nope"}""" },
        { "get_document_info", """{"documentId":"00000000-0000-0000-0000-000000000000"}""" },
        { "get_document_info", """{"documentId":null}""" },
        { "summarize_document", """{"documentId":"12"}""" },
        { "summarize_document", """{"documentId":"5f2b1e8a-1c3d-4e5f-8a9b-0c1d2e3f4a5b","extra":1}""" },
        { "list_my_folders", """{"anything":1}""" },
        { "list_my_folders", "[1]" },
    };

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task Arguments_that_fail_validation_are_a_422_nothing_runs_and_the_call_is_audited_as_failed(string tool, string? arguments)
    {
        var w = new ToolsWorld(Role.Admin);

        var result = await w.RunAsync(tool, arguments);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("invalid_arguments");
        var entry = w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ToolFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        await w.Folders.DidNotReceiveWithAnyArgs().ListReadableAsync(default, default, default);
        await w.Documents.DidNotReceiveWithAnyArgs().SearchAsync(default, default, default!, default, default, default);
        await w.Documents.DidNotReceiveWithAnyArgs().FindAsync(default, default, default, default);
    }

    [Fact]
    public async Task An_unused_optional_field_that_arrives_as_an_empty_string_counts_as_not_given()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Documents.SearchAsync(w.UserId, Role.Viewer, "leave", null, 10, Arg.Any<CancellationToken>()).Returns(new DocumentSearchPage([], 0));

        var result = await w.RunAsync("search_files", """{"nameQuery":"leave","folderId":""}""");

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_rejected_argument_leaves_no_typed_text_in_the_audit_row()
    {
        var w = new ToolsWorld(Role.Admin);

        await w.RunAsync("search_files", $$"""{"nameQuery":"{{Distinctive}}","{{Distinctive}}":"{{Distinctive}}"}""");

        Texts(w).ShouldAllBe(text => !text.Contains(Distinctive, StringComparison.OrdinalIgnoreCase));
    }

    public static TheoryData<string?> BadAuditRanges => new()
    {
        """{"to":"0001-01-01"}""",
        """{"to":"0001-01-05"}""",
        """{"from":"9999-12-31"}""",
        """{"from":"9999-12-31T23:59:59Z","to":"9999-12-31T23:59:59Z"}""",
        """{"from":"0001-01-01","to":"9999-12-31"}""",
        """{"from":"not a date"}""",
        """{"from":"2026-11-01","to":"2026-10-01"}""",
        """{"from":"2026-01-01","to":"2026-11-04"}""",
        """{"from":"2026-08-01"}""",
        """{"from":5}""",
        """{"to":"2026-11-04","extra":true}""",
    };

    [Theory]
    [MemberData(nameof(BadAuditRanges))]
    public async Task An_audit_range_that_is_not_a_date_is_backwards_or_longer_than_90_days_is_refused(string? arguments)
    {
        var w = new ToolsWorld(Role.Admin);

        var result = await w.RunAsync("get_audit_stats", arguments);

        result.Error.Code.ShouldBe("invalid_arguments");
        await w.AuditStats.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
    }

    [Fact]
    public async Task An_audit_range_of_exactly_90_days_is_accepted()
    {
        var w = new ToolsWorld(Role.Admin);
        w.AuditStats.GetAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => new AuditStatistics(call.ArgAt<DateTimeOffset>(0), call.ArgAt<DateTimeOffset>(1), new TurnCounts(0, 0, 0, 0, 0), 0, 0, 0, [], new ToolCallCounts(0, new Dictionary<string, int>()), new LoginCounts(0, 0)));

        var result = await w.RunAsync("get_audit_stats", """{"from":"2026-08-06T09:30:00Z","to":"2026-11-04T09:30:00Z"}""");

        result.IsSuccess.ShouldBeTrue();
    }

    // --- 429: the cap per token ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_sixth_call_with_one_token_is_a_429_and_is_audited_as_denied()
    {
        var w = new ToolsWorld(Role.Viewer);
        for (var i = 0; i < 5; i++)
        {
            (await w.RunAsync("list_my_folders")).IsSuccess.ShouldBeTrue($"call {i + 1}");
        }

        var sixth = await w.RunAsync("list_my_folders");

        sixth.Error.Code.ShouldBe("tool_call_limit");
        var last = w.Audit.Entries.Last();
        last.Action.ShouldBe(AuditActions.ToolDenied);
        last.Outcome.ShouldBe(AuditOutcome.Denied);
        w.Audit.Entries.Count.ShouldBe(6);
    }

    [Fact]
    public async Task The_cap_is_per_token_so_a_second_token_starts_again()
    {
        var w = new ToolsWorld(Role.Viewer, maxCalls: 2);
        await w.RunAsync("list_my_folders");
        await w.RunAsync("list_my_folders");
        (await w.RunAsync("list_my_folders")).Error.Code.ShouldBe("tool_call_limit");

        w.TokenId = "another-token";

        (await w.RunAsync("list_my_folders")).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Calls_that_are_refused_also_count_against_the_cap_so_probing_cannot_go_on_for_ever()
    {
        var w = new ToolsWorld(Role.Viewer, maxCalls: 3);
        await w.RunAsync("unknown_tool");
        await w.RunAsync("search_files", "{}");
        await w.RunAsync("get_audit_stats");

        (await w.RunAsync("list_my_folders")).Error.Code.ShouldBe("tool_call_limit");
    }

    // --- 504: the time limit ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_tool_that_takes_longer_than_its_limit_is_a_504_and_is_audited_as_failed()
    {
        var w = new ToolsWorld(Role.Viewer, timeout: TimeSpan.FromMilliseconds(50));
        w.Folders.ListReadableAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (IReadOnlyList<AccessibleFolder>)[];
            });

        var result = await w.RunAsync("list_my_folders");

        result.Error.Code.ShouldBe("tool_timeout");
        var entry = w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ToolFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_timeout_is_recorded_with_the_timeout_error_code()
    {
        var w = new ToolsWorld(Role.Viewer, timeout: TimeSpan.FromMilliseconds(50));
        w.Folders.ListReadableAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (IReadOnlyList<AccessibleFolder>)[];
            });

        await w.RunAsync("list_my_folders");

        w.Audit.Entries.Single().Details.ShouldBe("tool=list_my_folders;error=tool_timeout");
    }

    [Fact]
    public async Task A_caller_that_goes_away_is_still_audited_as_one_failed_call_and_the_cancellation_goes_on()
    {
        // The AI service gives up after 10 seconds and drops the connection: the call happened and must leave its row anyway.
        var w = new ToolsWorld(Role.Viewer);
        using var gone = new CancellationTokenSource();
        w.Folders.ListReadableAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await gone.CancelAsync();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (IReadOnlyList<AccessibleFolder>)[];
            });

        await Should.ThrowAsync<OperationCanceledException>(() => w.RunAsync("list_my_folders", null, gone.Token));

        var entry = w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ToolFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        entry.UserId.ShouldBe(w.UserId);
        entry.Details.ShouldBe("tool=list_my_folders;error=caller_aborted");
        w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task The_row_of_an_aborted_call_is_saved_with_a_token_of_its_own_not_the_cancelled_one_of_the_caller()
    {
        var w = new ToolsWorld(Role.Viewer);
        using var gone = new CancellationTokenSource();
        w.Folders.ListReadableAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await gone.CancelAsync();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (IReadOnlyList<AccessibleFolder>)[];
            });

        await Should.ThrowAsync<OperationCanceledException>(() => w.RunAsync("list_my_folders", null, gone.Token));

        await w.Db.Context.Received(1).SaveChangesAsync(Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
    }

    [Fact]
    public async Task A_tool_that_blows_up_is_audited_as_failed_and_the_exception_is_not_swallowed()
    {
        var w = new ToolsWorld(Role.Viewer);
        w.Folders.ListReadableAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<AccessibleFolder>>(_ => throw new InvalidOperationException("database is down"));

        await Should.ThrowAsync<InvalidOperationException>(() => w.RunAsync("list_my_folders"));

        w.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.ToolFailed);
        Texts(w).ShouldAllBe(text => !text.Contains("database is down", StringComparison.Ordinal));
    }

    // --- N7: results are capped and carry no text --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_search_asks_for_at_most_ten_files_and_the_result_says_when_there_are_more()
    {
        var w = new ToolsWorld(Role.Viewer);
        var many = Enumerable.Range(0, 10).Select(i => ToolsWorld.Document(fileName: $"File {i}.pdf")).ToList();
        w.Documents.SearchAsync(w.UserId, Role.Viewer, "file", null, 10, Arg.Any<CancellationToken>()).Returns(new DocumentSearchPage(many, 23));

        var result = await w.RunAsync("search_files", """{"nameQuery":"  file "}""");

        var search = result.Value.Result.ShouldBeOfType<SearchFilesResult>();
        search.Files.Count.ShouldBe(10);
        search.Total.ShouldBe(23);
        search.Truncated.ShouldBeTrue();
    }

    [Fact]
    public async Task The_search_is_for_the_caller_only_with_the_role_the_database_gave()
    {
        var w = new ToolsWorld(Role.Manager);
        var folder = Guid.NewGuid();
        w.Documents.SearchAsync(Arg.Any<Guid>(), Arg.Any<Role>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSearchPage([], 0));

        await w.RunAsync("search_files", $$"""{"nameQuery":"leave","folderId":"{{folder}}"}""");

        await w.Documents.Received(1).SearchAsync(w.UserId, Role.Manager, "leave", folder, 10, Arg.Any<CancellationToken>());
    }
}
