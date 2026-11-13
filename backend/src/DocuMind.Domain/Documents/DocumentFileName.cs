using System.Globalization;
using System.Text;
using DocuMind.Domain.Common;

namespace DocuMind.Domain.Documents;

/// <summary>
/// The file name a user sees. It is only a label: the file is stored under a random name and the label is never used as a
/// path. It is cleaned anyway, because it is shown to other people and ends up in logs of other systems.
/// </summary>
public static class DocumentFileName
{
    private const string Extension = ".pdf";

    public static Result<string> Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Result.Failure<string>(DocumentErrors.NameRequired);
        }

        // Only the last part of a path survives (a browser or a script may send "C:\\Users\\x\\a.pdf").
        var cleaned = StripInvisible(raw);
        var name = cleaned.Split('/', '\\')[^1].Trim();

        if (name.Length == 0 || name.Equals(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure<string>(DocumentErrors.NameRequired);
        }

        if (!name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure<string>(DocumentErrors.NotPdf);
        }

        return name.Length > Document.MaxFileNameLength
            ? Result.Failure<string>(DocumentErrors.NameTooLong)
            : name;
    }

    /// <summary>
    /// Drops control characters, line and paragraph separators and Unicode "format" characters. The format characters include
    /// the right-to-left override, which can make "report\u202Egpj.pdf" DISPLAY as "reportfdp.jpg", zero-width characters that
    /// hide differences, and the "tag" block (U+E0000...) that spells ASCII invisibly: text a person cannot see but a model may
    /// read. The walk is by code point, not by UTF-16 unit: the tag block is outside the BMP, and a unit-by-unit check sees
    /// only surrogates and lets it through.
    /// </summary>
    private static string StripInvisible(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (!Rune.IsControl(rune)
                && category is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }
}
