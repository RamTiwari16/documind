using FluentValidation;

namespace DocuMind.Application.Memories;

public sealed class ListMyMemoriesQueryValidator : AbstractValidator<ListMyMemoriesQuery>;

public sealed class DeleteMyMemoryCommandValidator : AbstractValidator<DeleteMyMemoryCommand>
{
    public DeleteMyMemoryCommandValidator() => RuleFor(c => c.MemoryId).NotEmpty();
}
