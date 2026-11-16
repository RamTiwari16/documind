using DocuMind.Application.Audit;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Outbox;

namespace DocuMind.Application.UnitTests.Audit;

/// <summary>Acceptance criterion C18: the audit retention purge removes rows older than the setting and nothing else; 0 keeps everything.</summary>
public class AuditRetentionPurgerTests
{
    private sealed class FixedAuditSettings(int? retentionDays) : IAuditSettings
    {
        public TimeSpan? Retention { get; } = retentionDays is { } days ? TimeSpan.FromDays(days) : null;
    }

    private readonly FakeDb _db = new();
    private readonly FakeClock _clock = FakeClock.At2026();

    private AuditRetentionPurger Purger(int? retentionDays) => new(_db.Context, _clock, new FixedAuditSettings(retentionDays));

    private AuditLog Add(TimeSpan age, string action = "auth.login_succeeded")
    {
        var row = AuditLog.Record(_clock.UtcNow - age, null, action, AuditOutcome.Success, null, null, null, null);
        _db.AuditLogs.Add(row);
        return row;
    }

    [Fact]
    public async Task Rows_older_than_the_retention_are_removed_and_newer_rows_are_kept()
    {
        var old = Add(TimeSpan.FromDays(91));
        var older = Add(TimeSpan.FromDays(400));
        var recent = Add(TimeSpan.FromDays(89));
        var today = Add(TimeSpan.Zero);

        var purged = await Purger(retentionDays: 90).PurgeAsync(CancellationToken.None);

        purged.ShouldBe(2);
        _db.AuditLogs.ShouldBe([recent, today], ignoreOrder: true);
        _db.AuditLogs.ShouldNotContain(old);
        _db.AuditLogs.ShouldNotContain(older);
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Nothing_is_purged_while_the_clock_reads_earlier_than_the_newest_row()
    {
        // The clock was reset to the past: the newest row is an hour "in the future". Every row would look old or young by
        // the wrong measure, and a purge cannot be undone.
        var old = Add(TimeSpan.FromDays(400));
        Add(-TimeSpan.FromHours(1));

        var purged = await Purger(retentionDays: 90).PurgeAsync(CancellationToken.None);

        purged.ShouldBe(0);
        _db.AuditLogs.ShouldContain(old);
        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task A_little_clock_drift_between_servers_does_not_stop_the_purge()
    {
        Add(TimeSpan.FromDays(400));
        Add(-TimeSpan.FromMinutes(2));

        var purged = await Purger(retentionDays: 90).PurgeAsync(CancellationToken.None);

        purged.ShouldBe(1);
    }

    [Fact]
    public async Task A_row_exactly_as_old_as_the_retention_is_kept()
    {
        var boundary = Add(TimeSpan.FromDays(90));

        (await Purger(90).PurgeAsync(CancellationToken.None)).ShouldBe(0);

        _db.AuditLogs.ShouldContain(boundary);
    }

    [Fact]
    public async Task With_the_setting_at_zero_nothing_is_ever_removed()
    {
        Add(TimeSpan.FromDays(10_000));
        Add(TimeSpan.FromDays(1));

        var purged = await Purger(retentionDays: null).PurgeAsync(CancellationToken.None);

        purged.ShouldBe(0);
        _db.AuditLogs.Count.ShouldBe(2);
        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Nothing_to_purge_means_no_save()
    {
        Add(TimeSpan.FromDays(1));

        (await Purger(90).PurgeAsync(CancellationToken.None)).ShouldBe(0);

        _db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task The_purge_touches_nothing_but_audit_rows()
    {
        Add(TimeSpan.FromDays(500));
        var outbox = OutboxMessage.Create("document.uploaded", """{"x":1}""", _clock.UtcNow - TimeSpan.FromDays(500));
        _db.OutboxMessages.Add(outbox);
        var folder = DocuMind.Domain.Folders.Folder.Create("Old folder", null, Guid.NewGuid(), _clock.UtcNow - TimeSpan.FromDays(500)).Value;
        _db.Folders.Add(folder);

        await Purger(30).PurgeAsync(CancellationToken.None);

        _db.AuditLogs.ShouldBeEmpty();
        _db.OutboxMessages.ShouldContain(outbox);
        _db.Folders.ShouldContain(folder);
    }

    [Fact]
    public async Task The_oldest_rows_go_first_and_at_most_one_batch_is_removed_per_call()
    {
        for (var i = 0; i < AuditRetentionPurger.BatchSize + 7; i++)
        {
            Add(TimeSpan.FromDays(100 + i));
        }

        var first = await Purger(30).PurgeAsync(CancellationToken.None);
        var second = await Purger(30).PurgeAsync(CancellationToken.None);

        first.ShouldBe(AuditRetentionPurger.BatchSize);
        second.ShouldBe(7);
        _db.AuditLogs.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_longer_clock_moves_the_cutoff_with_it()
    {
        var row = Add(TimeSpan.FromDays(10));
        (await Purger(30).PurgeAsync(CancellationToken.None)).ShouldBe(0);

        _clock.UtcNow = _clock.UtcNow.AddDays(25); // now the row is 35 days old

        (await Purger(30).PurgeAsync(CancellationToken.None)).ShouldBe(1);
        _db.AuditLogs.ShouldNotContain(row);
    }
}
