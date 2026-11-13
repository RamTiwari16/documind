namespace DocuMind.Domain.Documents;

/// <summary>A PDF starts with the five bytes <c>%PDF-</c>. The upload check looks at those, not at the name or the content type (spec 7).</summary>
public static class PdfSignature
{
    public const int HeaderLength = 5;

    private static ReadOnlySpan<byte> Marker => "%PDF-"u8;

    public static bool IsPdf(ReadOnlySpan<byte> header) => header.StartsWith(Marker);
}
