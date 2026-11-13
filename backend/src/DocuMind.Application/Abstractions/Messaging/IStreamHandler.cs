using DocuMind.Domain.Common;

namespace DocuMind.Application.Abstractions.Messaging;

/// <summary>
/// A use case whose answer is a stream of events (the chat turn). Everything that can fail BEFORE the first event is decided
/// in the returned task (validation, ownership, the upstream refusing the call), so the caller can still answer with an HTTP
/// status; once the task has succeeded, the events are the answer. Like every other handler it is registered behind the guard
/// decorator (authentication, then validation), so the streaming path cannot skip either (ADR-006, ADR-010).
/// </summary>
public interface IStreamHandler<in TRequest, TEvent>
{
    Task<Result<IAsyncEnumerable<TEvent>>> Handle(TRequest request, CancellationToken cancellationToken);
}
