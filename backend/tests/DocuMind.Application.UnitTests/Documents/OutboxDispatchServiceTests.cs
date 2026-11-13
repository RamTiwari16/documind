using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Documents;
using DocuMind.Domain.Outbox;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A4: the dispatcher publishes due messages in order, at least once, and backs off instead of skipping ahead.</summary>
public class OutboxDispatchServiceTests
{
    private readonly DocumentWorld _w = new();
    private readonly RecordingPublisher _publisher = new();

    private OutboxDispatchService Dispatcher() => new(_w.Db.Context, _publisher, _w.Clock);

    private OutboxMessage Queue(string type, string json, TimeSpan? ago = null)
    {
        var message = OutboxMessage.Create(type, json, _w.Clock.UtcNow - (ago ?? TimeSpan.Zero));
        _w.Db.OutboxMessages.Add(message);
        return message;
    }

    private static string Uploaded(Guid documentId, string? correlation = "corr-9") =>
        $$"""{"documentId":"{{documentId}}","folderId":"{{Guid.NewGuid()}}","storagePath":"a/b.pdf","contentHash":"{{new string('a', 64)}}","fileName":"a.pdf","correlationId":{{(correlation is null ? "null" : $"\"{correlation}\"")}}}""";

    [Fact]
    public async Task Due_messages_are_published_in_the_order_they_happened_and_marked_processed()
    {
        var second = Queue("document.deleted", """{"documentId":"22222222-2222-2222-2222-222222222222"}""", TimeSpan.FromSeconds(5));
        var first = Queue("document.uploaded", Uploaded(Guid.NewGuid()), TimeSpan.FromSeconds(10));

        var published = await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        published.ShouldBe(2);
        _publisher.Published.Select(p => p.RoutingKey).ShouldBe(["document.uploaded", "document.deleted"]);
        first.ProcessedAt.ShouldNotBeNull();
        second.ProcessedAt.ShouldNotBeNull();
        _w.Db.SaveCalls.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task The_correlation_id_in_the_payload_becomes_the_header()
    {
        Queue("document.uploaded", Uploaded(Guid.NewGuid(), "corr-77"), TimeSpan.FromSeconds(2));
        Queue("document.uploaded", Uploaded(Guid.NewGuid(), null), TimeSpan.FromSeconds(1));

        await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        _publisher.Published.Select(p => p.CorrelationId).ShouldBe(["corr-77", null]);
    }

    [Fact]
    public async Task Publishing_an_upload_moves_a_pending_document_to_processing()
    {
        var document = _w.AddDocument(DocumentStatus.Pending);
        Queue("document.uploaded", Uploaded(document.Id));

        await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        document.Status.ShouldBe(DocumentStatus.Processing);
    }

    [Theory]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public async Task A_late_publish_never_moves_a_finished_document_backwards(DocumentStatus status)
    {
        var document = _w.AddDocument(status);
        Queue("document.uploaded", Uploaded(document.Id));

        await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        document.Status.ShouldBe(status);
    }

    [Fact]
    public async Task A_delete_message_does_not_touch_any_document()
    {
        var document = _w.AddDocument(DocumentStatus.Pending);
        Queue("document.deleted", $$"""{"documentId":"{{document.Id}}"}""");

        await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        document.Status.ShouldBe(DocumentStatus.Pending);
    }

    [Fact]
    public async Task An_upload_message_for_a_document_deleted_meanwhile_is_still_published_and_marked_processed()
    {
        var message = Queue("document.uploaded", Uploaded(Guid.NewGuid()));

        var published = await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        published.ShouldBe(1);
        message.ProcessedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_failing_publish_records_the_failure_and_stops_so_later_messages_cannot_overtake_it()
    {
        var failing = Queue("document.uploaded", Uploaded(Guid.NewGuid()) + " ", TimeSpan.FromSeconds(10));
        var behind = Queue("document.deleted", """{"documentId":"33333333-3333-3333-3333-333333333333"}""", TimeSpan.FromSeconds(5));
        _publisher.FailWhenPayloadContains["storagePath"] = new IOException("broker unreachable");

        var published = await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        published.ShouldBe(0);
        failing.Attempts.ShouldBe(1);
        failing.LastError.ShouldNotBeNull();
        failing.ProcessedAt.ShouldBeNull();
        behind.ProcessedAt.ShouldBeNull();
        behind.Attempts.ShouldBe(0);
        _publisher.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task What_was_published_before_a_failure_stays_processed()
    {
        var ok = Queue("document.deleted", """{"documentId":"44444444-4444-4444-4444-444444444444"}""", TimeSpan.FromSeconds(10));
        var failing = Queue("document.uploaded", Uploaded(Guid.NewGuid()), TimeSpan.FromSeconds(5));
        _publisher.FailWhenPayloadContains["storagePath"] = new IOException("broker unreachable");

        var published = await Dispatcher().DispatchDueAsync(20, CancellationToken.None);

        published.ShouldBe(1);
        ok.ProcessedAt.ShouldNotBeNull();
        failing.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task A_message_that_is_backing_off_waits_for_its_turn()
    {
        var message = Queue("document.uploaded", Uploaded(Guid.NewGuid()));
        message.RecordFailure("earlier failure", _w.Clock.UtcNow);

        (await Dispatcher().DispatchDueAsync(20, CancellationToken.None)).ShouldBe(0);

        _w.Clock.UtcNow = _w.Clock.UtcNow.AddSeconds(3);
        (await Dispatcher().DispatchDueAsync(20, CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task A_processed_message_is_never_published_again()
    {
        var message = Queue("document.uploaded", Uploaded(Guid.NewGuid()));
        message.MarkProcessed(_w.Clock.UtcNow);

        (await Dispatcher().DispatchDueAsync(20, CancellationToken.None)).ShouldBe(0);

        _publisher.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task At_most_one_batch_is_taken_per_call()
    {
        for (var i = 0; i < 5; i++)
        {
            Queue("document.deleted", $$"""{"documentId":"{{Guid.NewGuid()}}"}""", TimeSpan.FromSeconds(10 - i));
        }

        (await Dispatcher().DispatchDueAsync(3, CancellationToken.None)).ShouldBe(3);
        (await Dispatcher().DispatchDueAsync(3, CancellationToken.None)).ShouldBe(2);
    }

    [Fact]
    public async Task With_nothing_due_nothing_is_saved()
    {
        (await Dispatcher().DispatchDueAsync(20, CancellationToken.None)).ShouldBe(0);

        _w.Db.SaveCalls.ShouldBe(0);
    }

    // --- failures must be visible, and a lost race must not crash the dispatcher ------------------------------------------

    [Fact]
    public async Task A_failed_publish_names_the_kind_of_failure_and_nothing_else()
    {
        Queue("document.uploaded", Uploaded(Guid.NewGuid()));
        _publisher.FailWhenPayloadContains["storagePath"] = new IOException("broker at 10.1.2.3 refused the password hunter2");
        var dispatcher = Dispatcher();

        await dispatcher.DispatchDueAsync(20, CancellationToken.None);

        dispatcher.LastFailure.ShouldBe(nameof(IOException));
    }

    [Fact]
    public async Task A_clean_run_reports_no_failure()
    {
        Queue("document.uploaded", Uploaded(Guid.NewGuid()));
        var dispatcher = Dispatcher();

        await dispatcher.DispatchDueAsync(20, CancellationToken.None);

        dispatcher.LastFailure.ShouldBeNull();
    }

    [Fact]
    public async Task A_document_that_changes_while_its_message_is_marked_does_not_make_the_message_go_out_twice()
    {
        // The delete that follows an upload can remove the document between the dispatcher's read and its save. The upload message
        // has gone out; it must be recorded as published all the same, or it would be sent again AFTER the delete.
        var document = _w.AddDocument(DocumentStatus.Pending);
        var message = Queue("document.uploaded", Uploaded(document.Id));
        _w.Db.SaveFailuresOnce.Enqueue(new DbUpdateConcurrencyException());
        var dispatcher = Dispatcher();

        var published = await dispatcher.DispatchDueAsync(20, CancellationToken.None);

        published.ShouldBe(1);
        message.ProcessedAt.ShouldNotBeNull();
        _w.Db.ClearTrackerCalls.ShouldBe(1);
        _w.Db.SaveCalls.ShouldBe(2); // the one that lost, then the one that records only the message
        _publisher.Published.ShouldHaveSingleItem();

        await Dispatcher().DispatchDueAsync(20, CancellationToken.None);
        _publisher.Published.ShouldHaveSingleItem(); // and never again
    }
}
