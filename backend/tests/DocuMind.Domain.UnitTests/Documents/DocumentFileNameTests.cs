using DocuMind.Domain.Documents;

namespace DocuMind.Domain.UnitTests.Documents;

/// <summary>A1: the file name is only a display string. It is cleaned, never used as a path, and must say it is a PDF.</summary>
public class DocumentFileNameTests
{
    [Theory]
    [InlineData("Leave policy.pdf", "Leave policy.pdf")]
    [InlineData("  Leave policy.pdf  ", "Leave policy.pdf")]
    [InlineData("REPORT.PDF", "REPORT.PDF")]
    [InlineData("Report.Pdf", "Report.Pdf")]
    [InlineData("छुट्टी नीति.pdf", "छुट्टी नीति.pdf")]
    [InlineData("a.b.c.pdf", "a.b.c.pdf")]
    public void An_ordinary_pdf_name_is_kept(string raw, string expected)
    {
        var result = DocumentFileName.Normalize(raw);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(expected);
    }

    [Theory]
    [InlineData(@"C:\Users\ram\Desktop\policy.pdf", "policy.pdf")]
    [InlineData("/etc/passwd.pdf", "passwd.pdf")]
    [InlineData("../../secrets/policy.pdf", "policy.pdf")]
    [InlineData(@"..\..\policy.pdf", "policy.pdf")]
    [InlineData("folder/sub/policy.pdf", "policy.pdf")]
    [InlineData("folder//policy.pdf", "policy.pdf")]
    public void Only_the_last_part_of_a_path_survives(string raw, string expected)
    {
        DocumentFileName.Normalize(raw).Value.ShouldBe(expected);
    }

    [Theory]
    [InlineData("a\u0000b.pdf", "ab.pdf")]
    [InlineData("a\nb\r.pdf", "ab.pdf")]
    [InlineData("a\tb.pdf", "ab.pdf")]
    [InlineData("a\u001Fb.pdf", "ab.pdf")]
    public void Control_characters_are_removed(string raw, string expected)
    {
        DocumentFileName.Normalize(raw).Value.ShouldBe(expected);
    }

    [Fact]
    public void Right_to_left_overrides_cannot_disguise_the_extension()
    {
        // "report" + RLO + "gpj.pdf" would be DISPLAYED as "reportfdp.jpg"; the format character is dropped instead.
        var result = DocumentFileName.Normalize("report\u202Egpj.pdf");

        result.Value.ShouldBe("reportgpj.pdf");
        result.Value.ShouldNotContain("\u202E");
    }

    [Fact]
    public void Zero_width_characters_are_removed()
    {
        DocumentFileName.Normalize("po\u200Blicy\u2060.pdf").Value.ShouldBe("policy.pdf");
    }

    [Theory]
    [InlineData(null, "Document.NameRequired")]
    [InlineData("", "Document.NameRequired")]
    [InlineData("   ", "Document.NameRequired")]
    [InlineData("folder/", "Document.NameRequired")]
    [InlineData(".pdf", "Document.NameRequired")]
    [InlineData(" .pdf ", "Document.NameRequired")]
    [InlineData("a.txt", "Document.NotPdf")]
    [InlineData("a.pdf.exe", "Document.NotPdf")]
    [InlineData("pdf", "Document.NotPdf")]
    [InlineData("a.pdf.", "Document.NotPdf")]
    public void A_name_that_is_empty_or_not_a_pdf_is_refused(string? raw, string code)
    {
        var result = DocumentFileName.Normalize(raw);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(code);
    }

    [Fact]
    public void A_name_of_exactly_the_maximum_length_is_accepted_and_one_more_is_refused()
    {
        var longest = new string('a', Document.MaxFileNameLength - 4) + ".pdf";

        DocumentFileName.Normalize(longest).IsSuccess.ShouldBeTrue();
        DocumentFileName.Normalize("a" + longest).Error.Code.ShouldBe("Document.NameTooLong");
    }
}
