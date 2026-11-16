using DocuMind.Application.Abstractions;
using DocuMind.Application.Audit;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Audit;

/// <summary>Acceptance criterion A9: what is recorded and how an Admin reads it back.</summary>
public class AuditHandlerTests
{
    private readonly FakeDb _db = new();
    private readonly FakeClock _clock = FakeClock.At2026();
    private readonly TestCurrentUser _user = TestCurrentUser.As(Role.Admin);

    private AuditTrail Trail(string? correlation = "corr-42") => new(_db.Context, _clock, new FixedCorrelation(correlation));

    [Fact]
    public void Record_stages_a_row_with_the_time_correlation_id_and_details_but_does_not_save()
    {
        Trail().Record(new AuditEntry("folder.created", AuditOutcome.Success, null, "Folder", "f-1", "name=x"));

        var row = _db.AuditLogs.ShouldHaveSingleItem();
        row.Action.ShouldBe("folder.created");
        row.OccurredAt.ShouldBe(_clock.UtcNow);
        row.CorrelationId.ShouldBe("corr-42");
        row.ResourceType.ShouldBe("Folder");
        row.ResourceId.ShouldBe("f-1");
        row.Details.ShouldBe("name=x");
        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public void Record_never_guesses_the_actor_from_who_is_signed_in()
    {
        // A signed-in Viewer who posts a login for an unknown email must not have that row blamed on them.
        Trail().Record(new AuditEntry("auth.login_failed", AuditOutcome.Failure));

        _db.AuditLogs.Single().UserId.ShouldBeNull();
    }

    [Fact]
    public void The_actor_of_a_row_is_exactly_what_the_entry_says()
    {
        var actor = Guid.NewGuid();

        Trail().Record(new AuditEntry("auth.login_succeeded", AuditOutcome.Success, actor));

        _db.AuditLogs.Single().UserId.ShouldBe(actor);
    }

    [Fact]
    public void A_row_without_a_correlation_id_is_recorded_without_one()
    {
        new AuditTrail(_db.Context, _clock, new FixedCorrelation(null)).Record(new AuditEntry("auth.login_failed", AuditOutcome.Failure));

        _db.AuditLogs.Single().CorrelationId.ShouldBeNull();
    }

    // --- GET /api/admin/audit ---------------------------------------------------------------------------------------

    private AuditLog Add(string action, Guid? user = null, int minutesAgo = 0, AuditOutcome outcome = AuditOutcome.Success)
    {
        var row = AuditLog.Record(_clock.UtcNow.AddMinutes(-minutesAgo), user, action, outcome, null, null, null, null);
        _db.AuditLogs.Add(row);
        return row;
    }

    private Task<DocuMind.Domain.Common.Result<PagedResult<AuditLogItem>>> List(ListAuditLogsQuery query) =>
        new ListAuditLogsQueryHandler(_db.Context).Handle(query, CancellationToken.None);

    [Fact]
    public async Task Entries_come_back_newest_first()
    {
        Add("a", minutesAgo: 30);
        Add("b", minutesAgo: 5);
        Add("c", minutesAgo: 60);

        var result = await List(new ListAuditLogsQuery());

        result.Value.Items.Select(i => i.Action).ShouldBe(["b", "a", "c"]);
        result.Value.TotalCount.ShouldBe(3);
    }

    [Fact]
    public async Task Entries_with_the_same_time_page_in_a_stable_order_without_gaps_or_repeats()
    {
        // The order is newest first, then Id descending (both descending so SQL Server can read the time index backwards).
        // Rows written in one request share a timestamp, so the tie-break decides which page they land on.
        var rows = Enumerable.Range(0, 7).Select(_ => Add("same.moment", minutesAgo: 10)).ToList();

        var first = await List(new ListAuditLogsQuery(Page: 1, PageSize: 3));
        var second = await List(new ListAuditLogsQuery(Page: 2, PageSize: 3));
        var third = await List(new ListAuditLogsQuery(Page: 3, PageSize: 3));

        var seen = first.Value.Items.Concat(second.Value.Items).Concat(third.Value.Items).Select(i => i.Id).ToList();
        seen.ShouldBe(rows.Select(r => r.Id).OrderByDescending(id => id).ToList());
    }

    [Fact]
    public async Task Filtering_by_user_returns_only_that_users_entries()
    {
        var me = Guid.NewGuid();
        Add("a", me);
        Add("b", Guid.NewGuid());
        Add("c", null);

        var result = await List(new ListAuditLogsQuery(UserId: me));

        result.Value.Items.ShouldHaveSingleItem().Action.ShouldBe("a");
    }

    [Fact]
    public async Task Filtering_by_action_matches_on_the_start_of_the_action()
    {
        Add("auth.login_failed");
        Add("auth.logout");
        Add("folder.created");

        var prefix = await List(new ListAuditLogsQuery(Action: "auth."));
        var exact = await List(new ListAuditLogsQuery(Action: "auth.logout"));

        prefix.Value.Items.Count.ShouldBe(2);
        exact.Value.Items.ShouldHaveSingleItem().Action.ShouldBe("auth.logout");
    }

    [Fact]
    public async Task Filtering_by_date_range_includes_both_ends()
    {
        Add("old", minutesAgo: 120);
        Add("start", minutesAgo: 60);
        Add("middle", minutesAgo: 30);
        Add("end", minutesAgo: 10);
        Add("future", minutesAgo: -50);

        var result = await List(new ListAuditLogsQuery(From: _clock.UtcNow.AddMinutes(-60), To: _clock.UtcNow.AddMinutes(-10)));

        result.Value.Items.Select(i => i.Action).ShouldBe(["end", "middle", "start"]);
    }

    [Fact]
    public async Task Paging_returns_the_requested_slice_and_the_total()
    {
        for (var i = 0; i < 5; i++)
        {
            Add($"e{i}", minutesAgo: i);
        }

        var result = await List(new ListAuditLogsQuery(Page: 2, PageSize: 2));

        result.Value.Items.Select(i => i.Action).ShouldBe(["e2", "e3"]);
        result.Value.TotalCount.ShouldBe(5);
        result.Value.Page.ShouldBe(2);
        result.Value.PageSize.ShouldBe(2);
    }

    [Fact]
    public async Task A_page_past_the_end_is_empty_not_an_error()
    {
        Add("a");

        var result = await List(new ListAuditLogsQuery(Page: 9, PageSize: 10));

        result.IsSuccess.ShouldBeTrue();
        result.Value.Items.ShouldBeEmpty();
        result.Value.TotalCount.ShouldBe(1);
    }

    [Fact]
    public async Task Items_expose_the_recorded_fields()
    {
        var user = Guid.NewGuid();
        var row = AuditLog.Record(_clock.UtcNow, user, "folder.created", AuditOutcome.Denied, "Folder", "f-1", "corr-1", "d");
        _db.AuditLogs.Add(row);

        var item = (await List(new ListAuditLogsQuery())).Value.Items.Single();

        item.ShouldBe(new AuditLogItem(row.Id, row.OccurredAt, user, "folder.created", AuditOutcome.Denied, "Folder", "f-1", "corr-1", "d"));
    }

    [Fact]
    public async Task Items_of_an_AI_turn_expose_the_model_template_sources_tokens_latency_and_flags()
    {
        var ai = new AuditAiDetails("document_question", "model-x", "system.v1", """["d-1"]""", 120, 12, 840, "no_relevant_chunks");
        var row = AuditLog.Record(_clock.UtcNow, Guid.NewGuid(), "chat.no_relevant_chunks", AuditOutcome.Success, "Chat", "c-1", "corr-1", "chat=c-1;sources=1", ai);
        _db.AuditLogs.Add(row);

        var item = (await List(new ListAuditLogsQuery(Action: "chat."))).Value.Items.Single();

        item.Intent.ShouldBe("document_question");
        item.Model.ShouldBe("model-x");
        item.TemplateVersion.ShouldBe("system.v1");
        item.SourcesJson.ShouldBe("""["d-1"]""");
        item.TokensIn.ShouldBe(120);
        item.TokensOut.ShouldBe(12);
        item.LatencyMs.ShouldBe(840);
        item.GuardrailFlags.ShouldBe("no_relevant_chunks");
    }

    [Fact]
    public void Record_keeps_the_AI_details_of_an_entry_on_the_staged_row()
    {
        var ai = new AuditAiDetails("document_question", "model-x", "system.v1", """["d-1"]""", 120, 12, 840, "refused");

        Trail().Record(new AuditEntry("chat.message_refused", AuditOutcome.Denied, Guid.NewGuid(), "Chat", "c-1", "chat=c-1;sources=1", ai));

        var row = _db.AuditLogs.Single();
        row.Model.ShouldBe("model-x");
        row.TemplateVersion.ShouldBe("system.v1");
        row.TokensOut.ShouldBe(12);
        row.GuardrailFlags.ShouldBe("refused");
    }

    [Fact]
    public void An_entry_without_AI_details_leaves_the_AI_columns_empty()
    {
        Trail().Record(new AuditEntry("folder.created", AuditOutcome.Success));

        var row = _db.AuditLogs.Single();
        row.Model.ShouldBeNull();
        row.SourcesJson.ShouldBeNull();
        row.TokensIn.ShouldBeNull();
    }
}
