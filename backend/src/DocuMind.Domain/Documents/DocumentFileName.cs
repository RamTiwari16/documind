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
    /// Drops control characters and Unicode "format" characters. The format characters include the right-to-left override,
    /// which can make "report\u202Egpj.pdf" DISPLAY as "reportfdp.jpg", and zero-width characters that hide differences.
    /// </summary>
    private static string StripInvisible(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (!char.IsControl(character) && CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.Format)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}
