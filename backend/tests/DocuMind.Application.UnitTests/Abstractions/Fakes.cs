using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Domain.Common;

namespace DocuMind.Application.UnitTests.Abstractions;

public sealed record CreateThing(string Name);

public sealed class CreateThingHandler : ICommandHandler<CreateThing, Guid>
{
    public Task<Result<Guid>> Handle(CreateThing command, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(Guid.NewGuid()));
}

public sealed record DeleteThing(Guid Id);

public sealed class DeleteThingHandler : ICommandHandler<DeleteThing>
{
    public Task<Result> Handle(DeleteThing command, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success());
}

public sealed record GetThing(Guid Id);

public sealed class GetThingHandler : IQueryHandler<GetThing, string>
{
    public Task<Result<string>> Handle(GetThing query, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success("thing"));
}

public sealed record UnhandledCommand;

public abstract class AbstractUnhandledCommandHandler : ICommandHandler<UnhandledCommand, string>
{
    public abstract Task<Result<string>> Handle(UnhandledCommand command, CancellationToken cancellationToken);
}
