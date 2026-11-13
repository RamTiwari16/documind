using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A16: a document nobody is going to answer for (lost message, dead-lettered poison message, worker down) becomes Failed.</summary>
public class StuckDocumentSweeperTests
{
    private readonly DocumentWorld _w = new();

    private StuckDocumentSweeper Sweeper() => new(_w.Db.Context, _w.Audit, _w.Clock, _w.Settings);

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    public async Task A_document_waiting_longer_than_the_limit_is_failed_as_timed_out(DocumentStatus status)
    {
        var document = _w.AddDocument(status);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(31);

        var swept = await Sweeper().SweepAsync(CancellationToken.None);

        swept.ShouldBe(1);
        document.Status.ShouldBe(DocumentStatus.Failed);
        document.ErrorCode.ShouldBe("Ingestion.TimedOut");
        _w.Db.SaveCalls.ShouldBe(1);
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.DocumentIngestionFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        entry.UserId.ShouldBeNull();
        entry.ResourceId.ShouldBe(document.Id.ToString());
        entry.Details.ShouldBe("error=Ingestion.TimedOut");
    }

    [Fact]
    public async Task A_document_that_has_waited_less_than_the_limit_is_left_alone()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(29);

        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(0);

        document.Status.ShouldBe(DocumentStatus.Processing);
        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public async Task Finished_documents_are_never_touched_however_old(DocumentStatus status)
    {
        var document = _w.AddDocument(status);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddDays(90);

        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(0);

        document.Status.ShouldBe(status);
    }

    [Fact]
    public async Task Only_the_stuck_documents_among_several_are_failed()
    {
        var stuck = _w.AddDocument(DocumentStatus.Processing);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(20);
        var recent = _w.AddDocument(DocumentStatus.Processing);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(15);

        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(1);

        stuck.Status.ShouldBe(DocumentStatus.Failed);
        recent.Status.ShouldBe(DocumentStatus.Processing);
    }

    [Fact]
    public async Task A_swept_document_can_be_reprocessed()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(31);
        await Sweeper().SweepAsync(CancellationToken.None);

        document.RequestReprocess(_w.Clock.UtcNow).IsSuccess.ShouldBeTrue();
    }
}
