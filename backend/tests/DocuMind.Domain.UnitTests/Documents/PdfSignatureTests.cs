using System.Text;
using DocuMind.Domain.Documents;

namespace DocuMind.Domain.UnitTests.Documents;

/// <summary>A1 (spec 7): a PDF is recognised by its first bytes, not by what the client says it is.</summary>
public class PdfSignatureTests
{
    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    [Theory]
    [InlineData("%PDF-1.7\n%âãÏÓ")]
    [InlineData("%PDF-2.0")]
    [InlineData("%PDF-")]
    public void Bytes_that_start_with_the_pdf_marker_are_a_pdf(string content)
    {
        PdfSignature.IsPdf(Bytes(content)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("%PDF")]
    [InlineData("%pdf-1.7")]
    [InlineData(" %PDF-1.7")]
    [InlineData("\n%PDF-1.7")]
    [InlineData("PK\u0003\u0004")]
    [InlineData("MZ")]
    [InlineData("<html>")]
    [InlineData("GIF89a")]
    public void Anything_else_is_not(string content)
    {
        PdfSignature.IsPdf(Bytes(content)).ShouldBeFalse();
    }

    [Fact]
    public void The_marker_is_five_bytes_long()
    {
        PdfSignature.HeaderLength.ShouldBe(5);
    }
}
