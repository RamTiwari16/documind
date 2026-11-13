using DocuMind.Application.Abstractions;
using DocuMind.Application.Documents;
using DocuMind.Application.UnitTests.TestSupport;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>Every command and query of the module has a validator (ADR-006); these are the rules.</summary>
public class DocumentValidatorTests
{
    [Fact]
    public void A_good_upload_command_is_valid()
    {
        new UploadDocumentCommandValidator().Validate(new UploadDocumentCommand(Guid.NewGuid(), "a.pdf", Pdf.Stream())).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void An_upload_needs_a_folder()
    {
        new UploadDocumentCommandValidator().Validate(new UploadDocumentCommand(Guid.Empty, "a.pdf", Pdf.Stream())).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void An_upload_needs_content()
    {
        new UploadDocumentCommandValidator().Validate(new UploadDocumentCommand(Guid.NewGuid(), "a.pdf", null!)).IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_upload_needs_a_file_name(string? name)
    {
        new UploadDocumentCommandValidator().Validate(new UploadDocumentCommand(Guid.NewGuid(), name!, Pdf.Stream())).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void A_file_name_is_capped_well_before_it_is_normalised()
    {
        var huge = new string('a', 5000) + ".pdf";

        new UploadDocumentCommandValidator().Validate(new UploadDocumentCommand(Guid.NewGuid(), huge, Pdf.Stream())).IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, 50, true)]
    [InlineData(1, Paging.MaxPageSize, true)]
    [InlineData(Paging.MaxPage, 1, true)]
    [InlineData(0, 50, false)]
    [InlineData(-1, 50, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, Paging.MaxPageSize + 1, false)]
    [InlineData(Paging.MaxPage + 1, 50, false)]
    public void Listing_pages_stay_inside_the_paging_limits(int page, int pageSize, bool valid)
    {
        new ListFolderDocumentsQueryValidator().Validate(new ListFolderDocumentsQuery(Guid.NewGuid(), page, pageSize)).IsValid.ShouldBe(valid);
    }

    [Fact]
    public void Listing_needs_a_folder()
    {
        new ListFolderDocumentsQueryValidator().Validate(new ListFolderDocumentsQuery(Guid.Empty)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void The_id_based_requests_need_an_id()
    {
        new GetDocumentQueryValidator().Validate(new GetDocumentQuery(Guid.Empty)).IsValid.ShouldBeFalse();
        new DeleteDocumentCommandValidator().Validate(new DeleteDocumentCommand(Guid.Empty)).IsValid.ShouldBeFalse();
        new ReprocessDocumentCommandValidator().Validate(new ReprocessDocumentCommand(Guid.Empty)).IsValid.ShouldBeFalse();
        new GetDocumentQueryValidator().Validate(new GetDocumentQuery(Guid.NewGuid())).IsValid.ShouldBeTrue();
    }
}
