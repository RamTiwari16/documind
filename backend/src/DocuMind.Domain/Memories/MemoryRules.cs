using System.Text.RegularExpressions;

namespace DocuMind.Domain.Memories;

/// <summary>
/// What a memory may be (spec component 5: "PII is never stored; max 20 memories per user"). The AI service applies the same rules
/// before it asks for a memory to be saved, but it is not trusted blindly and .NET owns the table, so they are repeated here.
/// </summary>
public static partial class MemoryRules
{
    /// <summary>
    /// A user keeps at most this many memories, and at most this many are used (sent to the AI service). The next one is not saved
    /// (nothing is deleted for them). The check and the save are not one atomic step: two simultaneous turns of one user can both
    /// pass it, so a race can exceed the limit by one. That is accepted; the memory list still shows every row so the user can delete.
    /// </summary>
    public const int MaxPerUser = 20;

    /// <summary>The longest memory, in characters, once trimmed.</summary>
    public const int MaxLength = 200;

    // A text this long is checked against a handful of patterns; a pathological one must not hold a request thread. A timeout counts as "may
    // be personal data": the backstop fails closed.
    private const int MatchTimeoutMilliseconds = 250;

    /// <summary>
    /// A pattern backstop for personal data: e-mail, phone number, Aadhaar number (12 digits, groups may be separated by a space or a
    /// dash) and PAN (five letters, four digits, a letter, in any letter case). It is deliberately a little wider than the AI service's
    /// detector, which checks Aadhaar numbers by their checksum: refusing a doubtful memory costs the user a re-phrase, storing a real
    /// number costs their privacy. It also refuses any run of ten or more digits (cards, accounts, whatever the grouping: single spaces
    /// or dashes between digits are ignored) and credential statements: password, passwd, passcode, pin, otp, cvv, cvc, api key, secret or token (a plural "s" allowed) as a
    /// whole word, followed within 20 characters (not crossing a full stop or a line break) by "is", ":", "=" or a run of three or more digits.
    /// </summary>
    public static bool ContainsPii(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            return Email().IsMatch(text) || InternationalPhone().IsMatch(text) || NationalPhone().IsMatch(text)
                || Aadhaar().IsMatch(text) || Pan().IsMatch(text) || LongDigitRun().IsMatch(text) || Credential().IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Email();

    /// <summary>"+" and then at least eight digits, with spaces, dashes, dots or brackets between them: "+91 98765 43210", "+1 415 555 2671".</summary>
    [GeneratedRegex(@"\+\s?\d[\d\s\-().]{6,16}\d", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex InternationalPhone();

    /// <summary>Ten digits in one run or as two groups of five ("98765 43210"), with an optional "0", "91" or "+91" in front.</summary>
    [GeneratedRegex(@"(?<!\d)(?:\+?91[\s\-]?|0)?\d{5}[\s\-]?\d{5}(?!\d)", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex NationalPhone();

    [GeneratedRegex(@"(?<!\d)\d{4}[\s\-]?\d{4}[\s\-]?\d{4}(?!\d)", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Aadhaar();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]{5}\d{4}[A-Za-z](?![A-Za-z0-9])", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Pan();

    /// <summary>A digit, then at least nine more, each optionally preceded by ONE space or dash: "4111 1111 1111 1111", "1234567890".</summary>
    [GeneratedRegex(@"\d(?:[ \-]?\d){9,}", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex LongDigitRun();

    /// <summary>
    /// A credential word (whole word, any case) and, within 20 characters, a whole-word "is", a colon, an equals sign or three digits
    /// in a row: "my password is x", "pin 1234", "api key: abc". "please pin the document" and "tokens of appreciation" do not match.
    /// </summary>
    [GeneratedRegex(
        @"\b(?:password|passwd|passcode|pin|otp|cvv|cvc|api[ _\-]?key|secret|token)s?\b[^.\n]{0,20}?(?:\bis\b|[:=]|\d{3})",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        MatchTimeoutMilliseconds)]
    private static partial Regex Credential();
}
