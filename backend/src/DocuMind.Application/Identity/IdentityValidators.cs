using DocuMind.Application.Abstractions;
using FluentValidation;

namespace DocuMind.Application.Identity;

public sealed class LoginCommandValidator : AbstractValidator<LoginCommand>
{
    public LoginCommandValidator()
    {
        // Length caps keep a hostile client from making the server hash megabytes. No format check on purpose.
        RuleFor(c => c.Email).NotEmpty().MaximumLength(EmailRules.MaxLength);
        RuleFor(c => c.Password).NotEmpty().MaximumLength(PasswordRules.MaxLength);
    }
}

public sealed class RefreshCommandValidator : AbstractValidator<RefreshCommand>
{
    public RefreshCommandValidator() => RuleFor(c => c.RefreshToken).MaximumLength(TokenRules.MaxLength);
}

public sealed class LogoutCommandValidator : AbstractValidator<LogoutCommand>
{
    public LogoutCommandValidator() => RuleFor(c => c.RefreshToken).MaximumLength(TokenRules.MaxLength);
}

public sealed class ListUsersQueryValidator : AbstractValidator<ListUsersQuery>
{
    public ListUsersQueryValidator()
    {
        RuleFor(q => q.Page).InclusiveBetween(1, Paging.MaxPage);
        RuleFor(q => q.PageSize).InclusiveBetween(1, Paging.MaxPageSize);
    }
}

public sealed class CreateUserCommandValidator : AbstractValidator<CreateUserCommand>
{
    public const int MaxDisplayNameLength = 100;
    public const int MaxDepartmentLength = 100;

    public CreateUserCommandValidator()
    {
        RuleFor(c => c.Email)
            .NotEmpty()
            .MaximumLength(EmailRules.MaxLength)
            .Must(EmailRules.LooksLikeAnEmail).WithMessage("'Email' must be an email address such as name@example.com.");
        RuleFor(c => c.DisplayName).NotEmpty().MaximumLength(MaxDisplayNameLength);
        // Identity enforces the full policy (upper, lower, digit); this is the cheap first gate.
        RuleFor(c => c.Password).NotEmpty().MinimumLength(PasswordRules.MinLength).MaximumLength(PasswordRules.MaxLength);
        RuleFor(c => c.Role).IsInEnum();
        RuleFor(c => c.Department).NotNull().MaximumLength(MaxDepartmentLength);
        RuleFor(c => c.Language).Must(l => l is "en" or "hi").WithMessage("'Language' must be 'en' or 'hi'.");
    }
}

public sealed class ChangeUserRoleCommandValidator : AbstractValidator<ChangeUserRoleCommand>
{
    public ChangeUserRoleCommandValidator()
    {
        RuleFor(c => c.UserId).NotEmpty();
        RuleFor(c => c.Role).IsInEnum();
    }
}

internal static class EmailRules
{
    public const int MaxLength = 256;

    /// <summary>One '@', no spaces, a dotted domain. Deliberately simple: Identity and the mail provider have the last word.</summary>
    public static bool LooksLikeAnEmail(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var at = value.IndexOf('@', StringComparison.Ordinal);
        if (at < 1 || at != value.LastIndexOf('@'))
        {
            return false;
        }

        var domain = value[(at + 1)..];
        return domain.Contains('.', StringComparison.Ordinal) && !domain.StartsWith('.') && !domain.EndsWith('.');
    }
}

internal static class PasswordRules
{
    public const int MinLength = 12;
    public const int MaxLength = 128;
}

internal static class TokenRules
{
    public const int MaxLength = 256;
}
