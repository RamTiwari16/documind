namespace DocuMind.Domain.Common;

/// <summary>Masking for personal data that must be recorded (audit rows) but never in clear.</summary>
public static class PiiMask
{
    private const string Hidden = "***";
    private const int MaxDomainLength = 255;

    /// <summary>"ram@example.com" becomes "r***@example.com". Anything that is not an email becomes "***".</summary>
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
        return domain.Length > MaxDomainLength ? Hidden : $"{trimmed[0]}{Hidden}@{domain}";
    }
}
