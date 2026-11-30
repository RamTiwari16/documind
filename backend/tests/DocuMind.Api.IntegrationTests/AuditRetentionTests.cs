using DocuMind.Application.Audit;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Outbox;
using DocuMind.Infrastructure.Audit;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

public sealed class AuditRetentionApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Audit:RetentionDays"] = "30",
        ["Audit:BackgroundJobs"] = "false", // the purge is driven by the test, not by the clock
    };
}

/// <summary>Acceptance criterion C18 on a real SQL Server: the purge removes audit rows older than the setting and nothing else.</summary>
public class AuditRetentionTests(AuditRetentionApiFactory factory) : IClassFixture<AuditRetentionApiFactory>
{
    private static AuditLog Row(string action, TimeSpan age) =>
        AuditLog.Record(DateTimeOffset.UtcNow - age, null, action, AuditOutcome.Success, null, null, null, null);

    [SqlServerFact]
    public async Task Old_audit_rows_are_purged_recent_ones_and_every_other_table_are_untouched()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var old = Row($"test.old.{tag}", TimeSpan.FromDays(31));
        var older = Row($"test.older.{tag}", TimeSpan.FromDays(400));
        var recent = Row($"test.recent.{tag}", TimeSpan.FromDays(29));
        var today = Row($"test.today.{tag}", TimeSpan.Zero);
        var chat = Chat.Create(Guid.NewGuid(), "ancient chat", DateTimeOffset.UtcNow.AddDays(-400));
        var outbox = OutboxMessage.Create("document.uploaded", """{"x":1}""", DateTimeOffset.UtcNow.AddDays(-400));
        using (var seed = factory.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AuditLogs.AddRange(old, older, recent, today);
            db.Chats.Add(chat);
            db.OutboxMessages.Add(outbox);
            await db.SaveChangesAsync();
        }

        int purged;
        using (var run = factory.Services.CreateScope())
        {
            purged = await run.ServiceProvider.GetRequiredService<AuditRetentionPurger>().PurgeAsync(CancellationToken.None);
        }

        using var check = factory.Services.CreateScope();
        var after = check.ServiceProvider.GetRequiredService<AppDbContext>();
        var surviving = await after.AuditLogs.Where(a => a.Action.EndsWith(tag)).Select(a => a.Action).ToListAsync();
        purged.ShouldBeGreaterThanOrEqualTo(2);
        surviving.ShouldBe([$"test.recent.{tag}", $"test.today.{tag}"], ignoreOrder: true);
        (await after.AuditLogs.AnyAsync(a => a.OccurredAt < DateTimeOffset.UtcNow.AddDays(-30))).ShouldBeFalse();
        (await after.Chats.AnyAsync(c => c.Id == chat.Id)).ShouldBeTrue("a purge of audit rows must not touch chats");
        (await after.OutboxMessages.AnyAsync(m => m.Id == outbox.Id)).ShouldBeTrue("nor the outbox");
    }

    [SqlServerFact]
    public void The_purge_job_is_hosted_with_the_application()
    {
        factory.Services.GetServices<IHostedService>().OfType<AuditRetentionJob>().ShouldHaveSingleItem();
    }

    private static AuditRetentionJob Job(IServiceProvider services, int days, bool backgroundJobs = true) => new(
        services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new AuditOptions { RetentionDays = days, BackgroundJobs = backgroundJobs, PurgeInterval = TimeSpan.FromMinutes(5) }),
        services.GetRequiredService<DocuMind.Infrastructure.Persistence.DatabaseReadiness>(),
        NullLogger<AuditRetentionJob>.Instance);

    [SqlServerTheory]
    [InlineData(0, true)]
    [InlineData(90, false)]
    public async Task The_job_does_nothing_and_ends_at_once_when_nothing_is_to_be_purged(int days, bool backgroundJobs)
    {
        using var job = Job(factory.Services, days, backgroundJobs);

        await job.StartAsync(CancellationToken.None);

        (await Task.WhenAny(job.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(5)))).ShouldBe(job.ExecuteTask);
    }

    [SqlServerFact]
    public async Task An_enabled_job_keeps_running_and_stops_cleanly_on_shutdown()
    {
        using var job = Job(factory.Services, days: 90);

        await job.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        job.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await job.StopAsync(CancellationToken.None);

        job.ExecuteTask.IsCompletedSuccessfully.ShouldBeTrue(); // a shutdown is not a fault
    }
}
