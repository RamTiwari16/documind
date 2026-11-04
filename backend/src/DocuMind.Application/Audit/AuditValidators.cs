using DocuMind.Application.Abstractions;
using DocuMind.Domain.Audit;
using FluentValidation;

namespace DocuMind.Application.Audit;

public sealed class ListAuditLogsQueryValidator : AbstractValidator<ListAuditLogsQuery>
{
    public ListAuditLogsQueryValidator()
    {
        RuleFor(q => q.Page).InclusiveBetween(1, Paging.MaxPage);
        RuleFor(q => q.PageSize).InclusiveBetween(1, Paging.MaxPageSize);
        RuleFor(q => q.Action).MaximumLength(AuditLog.MaxActionLength);
        RuleFor(q => q.To)
            .Must((query, to) => to >= query.From)
            .When(q => q.From is not null && q.To is not null)
            .WithMessage("'To' must not be earlier than 'From'.");
    }
}
