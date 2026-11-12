using DocuMind.Application.Abstractions;
using FluentValidation;

namespace DocuMind.Application.Documents;

public sealed class UploadDocumentCommandValidator : AbstractValidator<UploadDocumentCommand>
{
    /// <summary>Far more than a file name can be (see Document.MaxFileNameLength); stops absurd strings before they are processed.</summary>
    public const int MaxRawFileNameLength = 1000;

    public UploadDocumentCommandValidator()
    {
        RuleFor(c => c.FolderId).NotEmpty();
        RuleFor(c => c.FileName).NotEmpty().MaximumLength(MaxRawFileNameLength);
        RuleFor(c => c.Content).NotNull();
    }
}

public sealed class ListFolderDocumentsQueryValidator : AbstractValidator<ListFolderDocumentsQuery>
{
    public ListFolderDocumentsQueryValidator()
    {
        RuleFor(q => q.FolderId).NotEmpty();
        RuleFor(q => q.Page).InclusiveBetween(1, Paging.MaxPage);
        RuleFor(q => q.PageSize).InclusiveBetween(1, Paging.MaxPageSize);
    }
}

public sealed class GetDocumentQueryValidator : AbstractValidator<GetDocumentQuery>
{
    public GetDocumentQueryValidator() => RuleFor(q => q.DocumentId).NotEmpty();
}

public sealed class DeleteDocumentCommandValidator : AbstractValidator<DeleteDocumentCommand>
{
    public DeleteDocumentCommandValidator() => RuleFor(c => c.DocumentId).NotEmpty();
}

public sealed class ReprocessDocumentCommandValidator : AbstractValidator<ReprocessDocumentCommand>
{
    public ReprocessDocumentCommandValidator() => RuleFor(c => c.DocumentId).NotEmpty();
}
