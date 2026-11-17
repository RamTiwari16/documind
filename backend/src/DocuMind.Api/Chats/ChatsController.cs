using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Chats;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Chats;

public sealed record CreateChatRequest(string? Title);

public sealed record SendMessageRequest(string? Content);

/// <summary>
/// The chat endpoints of spec 4.7. A chat is private to its owner: someone else's chat id (an Admin's included) answers 404, exactly
/// like an id that does not exist. Asking a question streams the answer as server-sent events (ADR-010); everything that can fail
/// before the first event (an unknown chat, an invalid message, the AI service down) is an ordinary ProblemDetails status.
/// </summary>
[Route("api/chats")]
[Authorize]
public sealed class ChatsController : ApiControllerBase
{
    [HttpPost(Name = "CreateChat")]
    [ProducesResponseType<ChatSummary>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateAsync(
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] CreateChatRequest? body,
        [FromServices] ICommandHandler<CreateChatCommand, ChatSummary> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new CreateChatCommand(body?.Title), cancellationToken);
        // 201 with the chat and NO Location header: there is no route that reads a single chat (its messages are at /messages),
        // so a Location would point at a URL that does not exist.
        return result.IsFailure ? ProblemFor(result.Error) : StatusCode(StatusCodes.Status201Created, result.Value);
    }

    [HttpGet(Name = "ListMyChats")]
    [ProducesResponseType<PagedResult<ChatSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListAsync(
        [FromServices] IQueryHandler<ListMyChatsQuery, PagedResult<ChatSummary>> handler,
        CancellationToken cancellationToken,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListMyChatsQuery(page, pageSize), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpGet("{id:guid}/messages", Name = "GetChatMessages")]
    [ProducesResponseType<PagedResult<ChatMessageItem>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMessagesAsync(
        Guid id,
        [FromServices] IQueryHandler<GetChatMessagesQuery, PagedResult<ChatMessageItem>> handler,
        CancellationToken cancellationToken,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.MaxPageSize)
    {
        var result = await handler.Handle(new GetChatMessagesQuery(id, page, pageSize), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    /// <summary>
    /// Asks a question. The rate limit and the cap on concurrent streams run first (Order -1), before the body is read. The body limit
    /// is the 64 KB default of every /api route: a question is at most 2,000 characters. No response compression: it would hold events back.
    /// </summary>
    [HttpPost("{id:guid}/messages", Name = "SendChatMessage")]
    // The answer is a stream of server-sent events (meta, token, citations, done, error: spec 4.5), which OpenAPI cannot describe in
    // detail. The client reads it with fetch (ADR-014); this entry only says that the success body is an event stream.
    [Produces("text/event-stream")]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK, "text/event-stream")]
    [ServiceFilter(typeof(ChatRateLimitFilter), Order = -1)]
    public async Task<IActionResult> SendMessageAsync(
        Guid id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] SendMessageRequest? body,
        [FromServices] IStreamHandler<SendChatMessageRequest, AiChatEvent> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new SendChatMessageRequest(id, body?.Content ?? string.Empty), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : new ServerSentEventsResult(result.Value);
    }

    [HttpDelete("{id:guid}", Name = "DeleteChat")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteAsync(
        Guid id, [FromServices] ICommandHandler<DeleteChatCommand> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new DeleteChatCommand(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : NoContent();
    }
}
