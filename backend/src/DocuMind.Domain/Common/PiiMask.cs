namespace DocuMind.Domain.Common;

/// <summary>Masking for personal data that must be recorded (audit rows) but never in clear.</summary>
public static class PiiMask
{
    private const string Hidden = "***";
    private const int MaxDomainLength = 100;

    /// <summary>
    /// "ram@example.com" becomes "r***@example.com". Anything that is not an email becomes "***". The domain is kept for
    /// readability, so it may hold only letters, digits, dots and hyphens: an anonymous caller types this text, and it must
    /// not be able to smuggle audit-style fields or markup into a row an Admin reads later.
    /// </summary>
    public static string Email(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return Hidden;
        }

        var at = trimmed.LastIndexOf('@');
        if (at < 1 || at == trimmed.Length - 1)
        {
            return Hidden;
        }

        var domain = trimmed[(at + 1)..];
        if (domain.Length > MaxDomainLength || !domain.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
        {
            return Hidden;
        }

        var first = char.IsAsciiLetterOrDigit(trimmed[0]) ? trimmed[0] : '*';
        return $"{first}{Hidden}@{domain}";
    }
}
