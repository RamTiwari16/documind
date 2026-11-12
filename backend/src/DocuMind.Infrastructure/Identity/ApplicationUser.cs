using Microsoft.AspNetCore.Identity;

namespace DocuMind.Infrastructure.Identity;

/// <summary>The ASP.NET Core Identity user. Never leaves Infrastructure: Application sees <c>UserAccount</c>.</summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    public const int MaxDisplayNameLength = 100;
    public const int MaxDepartmentLength = 100;
    public const int LanguageLength = 2;

    public string DisplayName { get; set; } = string.Empty;

    public string Department { get; set; } = string.Empty;

    /// <summary>"en" or "hi": the language answers should use (spec 4.5).</summary>
    public string Language { get; set; } = "en";

    public DateTimeOffset CreatedAt { get; set; }
}
