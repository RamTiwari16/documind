using DocuMind.Domain.Folders;
using FluentValidation;

namespace DocuMind.Application.Folders;

public sealed class CreateFolderCommandValidator : AbstractValidator<CreateFolderCommand>
{
    public CreateFolderCommandValidator()
    {
        RuleFor(c => c.Name).NotEmpty().MaximumLength(Folder.MaxNameLength);
        RuleFor(c => c.Description).MaximumLength(Folder.MaxDescriptionLength);
    }
}

public sealed class GetFolderQueryValidator : AbstractValidator<GetFolderQuery>
{
    public GetFolderQueryValidator() => RuleFor(q => q.FolderId).NotEmpty();
}

public sealed class GetFolderPermissionsQueryValidator : AbstractValidator<GetFolderPermissionsQuery>
{
    public GetFolderPermissionsQueryValidator() => RuleFor(q => q.FolderId).NotEmpty();
}

public sealed class SetFolderPermissionsCommandValidator : AbstractValidator<SetFolderPermissionsCommand>
{
    public const int MaxGrants = 500;

    public SetFolderPermissionsCommandValidator()
    {
        RuleFor(c => c.FolderId).NotEmpty();

        // An empty list is valid: it means "remove everyone". A missing list is not.
        RuleFor(c => c.Grants)
            .NotNull()
            .Must(grants => grants is null || grants.Count <= MaxGrants)
            .WithMessage($"At most {MaxGrants} grants can be set at once.")
            .Must(grants => grants is null || grants.Select(g => g.UserId).Distinct().Count() == grants.Count)
            .WithMessage("Each user can appear only once.");

        RuleForEach(c => c.Grants).ChildRules(grant =>
        {
            grant.RuleFor(g => g.UserId).NotEmpty();
            grant.RuleFor(g => g.Access).IsInEnum();
        });
    }
}
