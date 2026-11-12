using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A5, A9 (flag), A14: what the worker's answers do to a document, including answers that arrive late or twice.</summary>
public class IngestionResultServiceTests
{
    private readonly DocumentWorld _w = new();

    private IngestionResultService Service() => new(_w.Db.Context, _w.Audit, _w.Clock);

    [Fact]
    public async Task An_ingested_event_makes_the_document_ready_with_its_chunk_count()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(2);

        var result = await Service().ApplyIngestedAsync(document.Id, 12, [], CancellationToken.None);

        result.ShouldBe(IngestionApplyResult.Applied);
        document.Status.ShouldBe(DocumentStatus.Ready);
        document.ChunkCount.ShouldBe(12);
        document.InjectionFlagged.ShouldBeFalse();
        document.UpdatedAt.ShouldBe(_w.Clock.UtcNow);
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Any_injection_flag_from_the_scan_flags_the_document()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);

        await Service().ApplyIngestedAsync(document.Id, 3, ["instruction_override", "data_exfiltration"], CancellationToken.None);

        document.InjectionFlagged.ShouldBeTrue();
    }

    [Fact]
    public async Task The_audit_entry_of_a_result_is_a_system_event_with_counts_but_no_names()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);

        await Service().ApplyIngestedAsync(document.Id, 3, ["role_override"], CancellationToken.None);

        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.DocumentIngested);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBeNull();
        entry.ResourceType.ShouldBe("Document");
        entry.ResourceId.ShouldBe(document.Id.ToString());
        entry.Details.ShouldBe("chunks=3;injectionFlags=1");
    }

    [Fact]
    public async Task An_ingested_event_for_a_document_that_no_longer_exists_is_ignored()
    {
        var result = await Service().ApplyIngestedAsync(Guid.NewGuid(), 3, [], CancellationToken.None);

        result.ShouldBe(IngestionApplyResult.Ignored);
        _w.Db.SaveCalls.ShouldBe(0);
        _w.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_ingested_event_twice_leaves_the_document_ready()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);

        await Service().ApplyIngestedAsync(document.Id, 5, [], CancellationToken.None);
        await Service().ApplyIngestedAsync(document.Id, 5, [], CancellationToken.None);

        document.Status.ShouldBe(DocumentStatus.Ready);
        document.ChunkCount.ShouldBe(5);
    }

    [Fact]
    public async Task A_success_after_a_timeout_repairs_a_failed_document()
    {
        var document = _w.AddDocument(DocumentStatus.Processing);
        document.MarkFailed("Ingestion.TimedOut", _w.Clock.UtcNow);

        await Service().ApplyIngestedAsync(document.Id, 7, [], CancellationToken.None);

        document.Status.ShouldBe(DocumentStatus.Ready);
        document.ErrorCode.ShouldBeNull();
    }

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    public async Task A_failed_event_fails_a_document_that_was_waiting_or_processing(DocumentStatus status)
    {
        var document = _w.AddDocument(status);

        var result = await Service().ApplyFailedAsync(document.Id, "Pdf.Encrypted", CancellationToken.None);

        result.ShouldBe(IngestionApplyResult.Applied);
        document.Status.ShouldBe(DocumentStatus.Failed);
        document.ErrorCode.ShouldBe("Pdf.Encrypted");
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.DocumentIngestionFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        entry.UserId.ShouldBeNull();
        entry.Details.ShouldBe("error=Pdf.Encrypted");
    }

    [Theory]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public async Task A_late_failed_event_cannot_overwrite_a_finished_document(DocumentStatus status)
    {
        var document = _w.AddDocument(status);
        var before = (document.Status, document.ErrorCode, document.ChunkCount);

        var result = await Service().ApplyFailedAsync(document.Id, "Embedding.Failed", CancellationToken.None);

        result.ShouldBe(IngestionApplyResult.Ignored);
        (document.Status, document.ErrorCode, document.ChunkCount).ShouldBe(before);
        _w.Db.SaveCalls.ShouldBe(0);
        _w.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_event_for_a_missing_document_is_ignored()
    {
        (await Service().ApplyFailedAsync(Guid.NewGuid(), "Pdf.Unreadable", CancellationToken.None)).ShouldBe(IngestionApplyResult.Ignored);
        _w.Db.SaveCalls.ShouldBe(0);
    }
}
