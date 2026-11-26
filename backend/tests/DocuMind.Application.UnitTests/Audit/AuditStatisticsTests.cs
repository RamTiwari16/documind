using DocuMind.Application.Audit;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Tools;

namespace DocuMind.Application.UnitTests.Audit;

/// <summary>
/// The aggregates behind the Admin-only <c>get_audit_stats</c> tool (M6 plan N3): counts, sums, an average and the most frequent flags.
/// Nothing in the answer names a user, an id or any text.
/// </summary>
public class AuditStatisticsTests
{
    private readonly FakeDb _db = new();
    private readonly FakeClock _clock = FakeClock.At2026();

    private AuditStatisticsService Service() => new(_db.Context);

    private DateTimeOffset From => _clock.UtcNow.AddDays(-7);

    private DateTimeOffset To => _clock.UtcNow;

    private void Row(string action, AuditOutcome outcome = AuditOutcome.Success, int daysAgo = 1, AuditAiDetails? ai = null, string? details = null) =>
        _db.AuditLogs.Add(AuditLog.Record(_clock.UtcNow.AddDays(-daysAgo), Guid.NewGuid(), action, outcome, "Chat", Guid.NewGuid().ToString(), "corr", details, ai));

    [Fact]
    public async Task Turns_are_counted_by_how_they_ended()
    {
        Row(AuditActions.ChatMessageAnswered);
        Row(AuditActions.ChatMessageAnswered);
        Row(AuditActions.ChatMessageRefused, AuditOutcome.Denied);
        Row(AuditActions.ChatNoRelevantChunks);
        Row(AuditActions.ChatMessageFailed, AuditOutcome.Failure);
        Row(AuditActions.ChatMessageFailed, AuditOutcome.Failure);
        Row(AuditActions.ChatMessageFailed, AuditOutcome.Failure);
        Row(AuditActions.ChatAnswerBlocked, AuditOutcome.Denied);
        Row(AuditActions.ChatPermissionLeakBlocked, AuditOutcome.Denied);

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.Turns.ShouldBe(new TurnCounts(Answered: 2, Refused: 1, NoRelevantChunks: 1, Failed: 3, Blocked: 2));
    }

    [Fact]
    public async Task Only_rows_inside_the_range_count()
    {
        Row(AuditActions.ChatMessageAnswered, daysAgo: 1);
        Row(AuditActions.ChatMessageAnswered, daysAgo: 20);
        Row(AuditActions.LoginFailed, AuditOutcome.Failure, daysAgo: 30);

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.Turns.Answered.ShouldBe(1);
        stats.Logins.Failed.ShouldBe(0);
        stats.From.ShouldBe(From);
        stats.To.ShouldBe(To);
    }

    [Fact]
    public async Task Tokens_are_summed_and_the_latency_is_averaged_over_the_turns()
    {
        Row(AuditActions.ChatMessageAnswered, ai: new AuditAiDetails(TokensIn: 100, TokensOut: 10, LatencyMs: 1000));
        Row(AuditActions.ChatMessageAnswered, ai: new AuditAiDetails(TokensIn: 50, TokensOut: 5, LatencyMs: 2000));
        Row(AuditActions.ChatMessageFailed, AuditOutcome.Failure, ai: new AuditAiDetails(LatencyMs: 3000));

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.TokensIn.ShouldBe(150);
        stats.TokensOut.ShouldBe(15);
        stats.AvgLatencyMs.ShouldBe(2000);
    }

    [Fact]
    public async Task With_no_turns_everything_is_zero_and_nothing_fails()
    {
        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.Turns.ShouldBe(new TurnCounts(0, 0, 0, 0, 0));
        stats.TokensIn.ShouldBe(0);
        stats.TokensOut.ShouldBe(0);
        stats.AvgLatencyMs.ShouldBe(0);
        stats.TopFlags.ShouldBeEmpty();
        stats.ToolCalls.Total.ShouldBe(0);
        stats.ToolCalls.ByTool.ShouldBeEmpty();
        stats.Logins.ShouldBe(new LoginCounts(0, 0));
    }

    [Fact]
    public async Task The_top_flags_are_the_most_frequent_first_ties_by_name_and_at_most_ten()
    {
        for (var i = 0; i < 3; i++)
        {
            Row(AuditActions.ChatMessageAnswered, ai: new AuditAiDetails(GuardrailFlags: "pii_masked,tool_used"));
        }

        Row(AuditActions.ChatMessageAnswered, ai: new AuditAiDetails(GuardrailFlags: "tool_used"));
        for (var i = 0; i < 12; i++)
        {
            Row(AuditActions.ChatMessageRefused, AuditOutcome.Denied, ai: new AuditAiDetails(GuardrailFlags: $"flag_{i:00}"));
        }

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.TopFlags.Count.ShouldBe(ToolLimits.MaxTopFlags);
        stats.TopFlags[0].ShouldBe(new FlagCount("tool_used", 4));
        stats.TopFlags[1].ShouldBe(new FlagCount("pii_masked", 3));
        stats.TopFlags[2].ShouldBe(new FlagCount("flag_00", 1));
    }

    [Fact]
    public async Task The_top_flags_are_computed_from_the_newest_rows_when_there_are_more_than_the_cap()
    {
        for (var i = 0; i < AuditStatisticsService.MaxFlagRows; i++)
        {
            Row(AuditActions.ChatMessageAnswered, daysAgo: 5, ai: new AuditAiDetails(GuardrailFlags: "old_flag"));
        }

        for (var i = 0; i < 10; i++)
        {
            Row(AuditActions.ChatMessageAnswered, daysAgo: 1, ai: new AuditAiDetails(GuardrailFlags: "new_flag"));
        }

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.TopFlags.Single(f => f.Flag == "new_flag").Count.ShouldBe(10, "the newest rows win");
        stats.TopFlags.Single(f => f.Flag == "old_flag").Count.ShouldBe(AuditStatisticsService.MaxFlagRows - 10);
        stats.Turns.Answered.ShouldBe(AuditStatisticsService.MaxFlagRows + 10, "the counts use every row");
    }

    [Fact]
    public async Task Tool_calls_are_counted_in_total_and_by_tool_from_the_per_call_rows()
    {
        Row(AuditActions.ToolCalled, details: "tool=search_files");
        Row(AuditActions.ToolCalled, details: "tool=search_files");
        Row(AuditActions.ToolCalled, details: "tool=list_my_folders");
        Row(AuditActions.ToolDenied, AuditOutcome.Denied, details: "tool=get_audit_stats");
        Row(AuditActions.ToolFailed, AuditOutcome.Failure, details: "tool=search_files;error=invalid_arguments");
        Row(AuditActions.ToolDenied, AuditOutcome.Denied, details: "tool=unknown");

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.ToolCalls.Total.ShouldBe(6);
        stats.ToolCalls.ByTool.ShouldBe(
            new Dictionary<string, int> { ["search_files"] = 3, ["list_my_folders"] = 1, ["get_audit_stats"] = 1, ["unknown"] = 1 },
            ignoreOrder: true);
    }

    [Fact]
    public async Task Logins_are_counted_as_succeeded_and_failed()
    {
        Row(AuditActions.LoginSucceeded);
        Row(AuditActions.LoginSucceeded);
        Row(AuditActions.LoginFailed, AuditOutcome.Failure);

        var stats = await Service().GetAsync(From, To, CancellationToken.None);

        stats.Logins.ShouldBe(new LoginCounts(Succeeded: 2, Failed: 1));
    }

    [Fact]
    public void The_answer_names_no_user_no_resource_id_and_no_text()
    {
        // Exact names: "Answered" is a count of turns, "Answer" would be text.
        string[] forbidden = ["User", "UserId", "ResourceId", "ResourceType", "CorrelationId", "Details", "Text", "Email", "Question", "Answer"];
        var types = new[]
        {
            typeof(AuditStatistics), typeof(TurnCounts), typeof(FlagCount), typeof(ToolCallCounts), typeof(LoginCounts),
        };

        types.SelectMany(t => t.GetProperties().Select(p => $"{t.Name}.{p.Name}"))
            .Where(name => forbidden.Contains(name[(name.IndexOf('.', StringComparison.Ordinal) + 1)..], StringComparer.OrdinalIgnoreCase))
            .ShouldBeEmpty();
    }
}
