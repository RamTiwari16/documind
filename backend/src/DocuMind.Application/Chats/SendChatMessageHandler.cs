using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Domain.Common;

namespace DocuMind.Application.Chats;

/// <summary>
/// Asks a question in a chat and returns the answer as events (spec 5.1). Behind the same guard decorator as every other use case
/// (authentication, then validation), so the streaming path cannot skip either. Everything up to the first event of the answer
/// is decided in the returned task: a failure there is an HTTP status, never a half-open stream.
/// </summary>
public sealed class SendChatMessageHandler(ICommandHandler<StartChatTurnCommand, ChatTurn> start, ChatStreamProcessor processor)
    : IStreamHandler<SendChatMessageRequest, AiChatEvent>
{
    public async Task<Result<IAsyncEnumerable<AiChatEvent>>> Handle(SendChatMessageRequest request, CancellationToken cancellationToken)
    {
        var turn = await start.Handle(new StartChatTurnCommand(request.ChatId, request.Content), cancellationToken);
        return turn.IsFailure
            ? Result.Failure<IAsyncEnumerable<AiChatEvent>>(turn.Error)
            : await processor.StartAsync(turn.Value, cancellationToken);
    }
}
