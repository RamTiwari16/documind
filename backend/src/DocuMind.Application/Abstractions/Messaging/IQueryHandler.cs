using DocuMind.Domain.Common;

namespace DocuMind.Application.Abstractions.Messaging;

public interface IQueryHandler<in TQuery, TResult>
{
    Task<Result<TResult>> Handle(TQuery query, CancellationToken cancellationToken);
}
