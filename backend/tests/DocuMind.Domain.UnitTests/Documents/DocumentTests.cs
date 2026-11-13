using DocuMind.Domain.Common;
using DocuMind.Domain.Documents;

namespace DocuMind.Domain.UnitTests.Documents;

/// <summary>A1, A5, A6: how a document is created and how its status may change.</summary>
public class DocumentTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Now.AddMinutes(5);
    private static readonly Guid Folder = Guid.NewGuid();
    private static readonly Guid Uploader = Guid.NewGuid();
    private static readonly string Hash = new('a', 64);

    private static Document NewDocument() =>
        Document.Create(Folder, "Leave policy.pdf", "abc/0123.pdf", 2048, Hash, Uploader, Now).Value;

    private static Document In(DocumentStatus status)
    {
        var document = NewDocument();
        switch (status)
        {
            case DocumentStatus.Processing:
                document.MarkProcessing(Now);
                break;
            case DocumentStatus.Ready:
                document.MarkReady(7, false, Now);
                break;
            case DocumentStatus.Failed:
                document.MarkFailed("Pdf.Encrypted", Now);
                break;
        }

        return document;
    }

    [Fact]
    public void A_new_document_is_pending_and_records_who_uploaded_what_and_when()
    {
        var document = NewDocument();

        document.Id.ShouldNotBe(Guid.Empty);
        document.FolderId.ShouldBe(Folder);
        document.FileName.ShouldBe("Leave policy.pdf");
        document.StoragePath.ShouldBe("abc/0123.pdf");
        document.SizeBytes.ShouldBe(2048);
        document.ContentHash.ShouldBe(Hash);
        document.UploadedBy.ShouldBe(Uploader);
        document.Status.ShouldBe(DocumentStatus.Pending);
        document.ChunkCount.ShouldBe(0);
        document.InjectionFlagged.ShouldBeFalse();
        document.ErrorCode.ShouldBeNull();
        document.CreatedAt.ShouldBe(Now);
        document.UpdatedAt.ShouldBe(Now);
    }

    [Fact]
    public void The_file_name_is_cleaned_on_the_way_in()
    {
        var document = Document.Create(Folder, @"C:\temp\Leave policy.pdf", "abc/0123.pdf", 10, Hash, Uploader, Now).Value;

        document.FileName.ShouldBe("Leave policy.pdf");
    }

    [Theory]
    [InlineData("notes.txt", "abc/0123.pdf", 10L, "Document.NotPdf")]
    [InlineData("", "abc/0123.pdf", 10L, "Document.NameRequired")]
    [InlineData("a.pdf", "", 10L, "Document.StoragePathRequired")]
    [InlineData("a.pdf", "   ", 10L, "Document.StoragePathRequired")]
    [InlineData("a.pdf", "abc/0123.pdf", 0L, "Document.Empty")]
    [InlineData("a.pdf", "abc/0123.pdf", -5L, "Document.Empty")]
    public void Create_refuses_invalid_input(string name, string path, long size, string code)
    {
        var result = Document.Create(Folder, name, path, size, Hash, Uploader, Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ZZZZ")]
    public void Create_refuses_a_content_hash_that_is_not_sha256_hex(string hash)
    {
        Document.Create(Folder, "a.pdf", "abc/0123.pdf", 10, hash, Uploader, Now).Error.Code.ShouldBe("Document.InvalidHash");
    }

    [Fact]
    public void The_content_hash_is_stored_in_lower_case()
    {
        var document = Document.Create(Folder, "a.pdf", "abc/0123.pdf", 10, new string('A', 64), Uploader, Now).Value;

        document.ContentHash.ShouldBe(new string('a', 64));
    }

    [Fact]
    public void Publishing_the_upload_moves_a_pending_document_to_processing()
    {
        var document = NewDocument();

        document.MarkProcessing(Later);

        document.Status.ShouldBe(DocumentStatus.Processing);
        document.UpdatedAt.ShouldBe(Later);
    }

    [Theory]
    [InlineData(DocumentStatus.Processing)]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public void Publishing_again_never_moves_a_document_backwards(DocumentStatus status)
    {
        var document = In(status);

        document.MarkProcessing(Later);

        document.Status.ShouldBe(status);
    }

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public void A_successful_ingestion_makes_the_document_ready_from_any_status(DocumentStatus status)
    {
        var document = In(status);

        document.MarkReady(12, injectionFlagged: true, Later);

        document.Status.ShouldBe(DocumentStatus.Ready);
        document.ChunkCount.ShouldBe(12);
        document.InjectionFlagged.ShouldBeTrue();
        document.ErrorCode.ShouldBeNull();
        document.UpdatedAt.ShouldBe(Later);
    }

    [Fact]
    public void A_later_success_without_flags_clears_an_earlier_flag()
    {
        var document = In(DocumentStatus.Ready);
        document.MarkReady(5, injectionFlagged: true, Now);

        document.MarkReady(5, injectionFlagged: false, Later);

        document.InjectionFlagged.ShouldBeFalse();
    }

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    public void A_failure_applies_while_the_document_is_waiting_or_processing(DocumentStatus status)
    {
        var document = In(status);

        var applied = document.MarkFailed("Pdf.Encrypted", Later);

        applied.ShouldBeTrue();
        document.Status.ShouldBe(DocumentStatus.Failed);
        document.ErrorCode.ShouldBe("Pdf.Encrypted");
        document.UpdatedAt.ShouldBe(Later);
    }

    [Theory]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public void A_late_failure_cannot_overwrite_a_finished_document(DocumentStatus status)
    {
        var document = In(status);
        var before = (document.Status, document.ErrorCode, document.UpdatedAt);

        var applied = document.MarkFailed("Embedding.Failed", Later);

        applied.ShouldBeFalse();
        (document.Status, document.ErrorCode, document.UpdatedAt).ShouldBe(before);
    }

    [Fact]
    public void An_error_code_is_capped_so_it_always_fits_its_column()
    {
        var document = NewDocument();

        document.MarkFailed(new string('x', 500), Later);

        document.ErrorCode!.Length.ShouldBe(Document.MaxErrorCodeLength);
    }

    [Theory]
    [InlineData(DocumentStatus.Ready)]
    [InlineData(DocumentStatus.Failed)]
    public void A_finished_document_can_be_reprocessed(DocumentStatus status)
    {
        var document = In(status);

        var result = document.RequestReprocess(Later);

        result.IsSuccess.ShouldBeTrue();
        document.Status.ShouldBe(DocumentStatus.Pending);
        document.ErrorCode.ShouldBeNull();
        document.UpdatedAt.ShouldBe(Later);
    }

    [Fact]
    public void Reprocessing_keeps_the_chunk_count_of_what_is_searchable_until_the_new_result_arrives()
    {
        var document = In(DocumentStatus.Ready);
        document.MarkReady(9, true, Now);

        document.RequestReprocess(Later);

        document.ChunkCount.ShouldBe(9);
        document.InjectionFlagged.ShouldBeTrue();
    }

    [Theory]
    [InlineData(DocumentStatus.Pending)]
    [InlineData(DocumentStatus.Processing)]
    public void A_document_that_is_still_being_worked_on_cannot_be_reprocessed(DocumentStatus status)
    {
        var document = In(status);

        var result = document.RequestReprocess(Later);

        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.Conflict);
        result.Error.Code.ShouldBe("Document.AlreadyProcessing");
        document.Status.ShouldBe(status);
    }

    [Fact]
    public void A_stuck_document_is_recognised_by_status_and_age()
    {
        var waiting = NewDocument();
        var processing = In(DocumentStatus.Processing);
        var ready = In(DocumentStatus.Ready);

        waiting.IsStuck(Now.AddMinutes(31), TimeSpan.FromMinutes(30)).ShouldBeTrue();
        processing.IsStuck(Now.AddMinutes(31), TimeSpan.FromMinutes(30)).ShouldBeTrue();
        waiting.IsStuck(Now.AddMinutes(29), TimeSpan.FromMinutes(30)).ShouldBeFalse();
        ready.IsStuck(Now.AddDays(30), TimeSpan.FromMinutes(30)).ShouldBeFalse();
    }
}
