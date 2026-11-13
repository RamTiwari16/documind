using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Outbox;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>Published outbox rows hold the original file name, so they do not live for ever (security review F9 of M2).</summary>
public class OutboxPurgerTests
{
    private readonly DocumentWorld _w = new();

    private OutboxPurger Purger() => new(_w.Db.Context, _w.Clock, _w.Settings);

    private OutboxMessage Add(string type, TimeSpan? publishedAgo)
    {
        var message = OutboxMessage.Create(type, """{"fileName":"Aadhaar 1234 - Ram Kumar.pdf"}""", _w.Clock.UtcNow - TimeSpan.FromDays(30));
        if (publishedAgo is { } ago)
        {
            message.MarkProcessed(_w.Clock.UtcNow - ago);
        }

        _w.Db.OutboxMessages.Add(message);
        return message;
    }

    [Fact]
    public async Task A_message_published_longer_ago_than_the_retention_is_removed()
    {
        var old = Add("document.uploaded", TimeSpan.FromDays(8));

        var purged = await Purger().PurgeAsync(CancellationToken.None);

        purged.ShouldBe(1);
        _w.Db.OutboxMessages.ShouldNotContain(old);
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_recently_published_message_is_kept()
    {
        var recent = Add("document.uploaded", TimeSpan.FromDays(6));

        (await Purger().PurgeAsync(CancellationToken.None)).ShouldBe(0);

        _w.Db.OutboxMessages.ShouldContain(recent);
        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task A_message_that_has_not_been_published_is_never_removed_however_old()
    {
        var waiting = Add("document.uploaded", publishedAgo: null);

        (await Purger().PurgeAsync(CancellationToken.None)).ShouldBe(0);

        _w.Db.OutboxMessages.ShouldContain(waiting);
    }

    [Fact]
    public async Task At_most_one_batch_is_removed_per_call()
    {
        for (var i = 0; i < OutboxPurger.BatchSize + 5; i++)
        {
            Add("document.deleted", TimeSpan.FromDays(10));
        }

        (await Purger().PurgeAsync(CancellationToken.None)).ShouldBe(OutboxPurger.BatchSize);
        (await Purger().PurgeAsync(CancellationToken.None)).ShouldBe(5);
    }
}
