using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Domain.Common;
using FluentValidation;

namespace DocuMind.Application.Abstractions.Pipeline;

// Constructors are public so ActivatorUtilities can build these closed generics by reflection (see DependencyInjection).
internal sealed class GuardedCommandHandler<TCommand>(
    ICommandHandler<TCommand> inner,
    ICurrentUser user,
    IEnumerable<IValidator<TCommand>> validators) : ICommandHandler<TCommand>
{
    public async Task<Result> Handle(TCommand command, CancellationToken cancellationToken)
    {
        var error = await RequestGuard.CheckAsync(command, user, validators, cancellationToken);
        return error is not null ? Result.Failure(error) : await inner.Handle(command, cancellationToken);
    }
}

internal sealed class GuardedCommandHandler<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    ICurrentUser user,
    IEnumerable<IValidator<TCommand>> validators) : ICommandHandler<TCommand, TResult>
{
    public async Task<Result<TResult>> Handle(TCommand command, CancellationToken cancellationToken)
    {
        var error = await RequestGuard.CheckAsync(command, user, validators, cancellationToken);
        return error is not null ? Result.Failure<TResult>(error) : await inner.Handle(command, cancellationToken);
    }
}

internal sealed class GuardedQueryHandler<TQuery, TResult>(
    IQueryHandler<TQuery, TResult> inner,
    ICurrentUser user,
    IEnumerable<IValidator<TQuery>> validators) : IQueryHandler<TQuery, TResult>
{
    public async Task<Result<TResult>> Handle(TQuery query, CancellationToken cancellationToken)
    {
        var error = await RequestGuard.CheckAsync(query, user, validators, cancellationToken);
        return error is not null ? Result.Failure<TResult>(error) : await inner.Handle(query, cancellationToken);
    }
}

internal sealed class GuardedStreamHandler<TRequest, TEvent>(
    IStreamHandler<TRequest, TEvent> inner,
    ICurrentUser user,
    IEnumerable<IValidator<TRequest>> validators) : IStreamHandler<TRequest, TEvent>
{
    public async Task<Result<IAsyncEnumerable<TEvent>>> Handle(TRequest request, CancellationToken cancellationToken)
    {
        var error = await RequestGuard.CheckAsync(request, user, validators, cancellationToken);
        return error is not null ? Result.Failure<IAsyncEnumerable<TEvent>>(error) : await inner.Handle(request, cancellationToken);
    }
}
