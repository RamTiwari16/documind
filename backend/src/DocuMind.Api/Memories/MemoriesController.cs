using DocuMind.Api.Http;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Memories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Memories;

/// <summary>
/// What the assistant remembers about the signed-in user (spec 4.7, component 5). Every role may list and delete its OWN memories;
/// somebody else's memory (an Admin's included) answers 404, exactly like an id that does not exist. There is deliberately no POST
/// and no PUT: a memory is created only by the chat, when the user explicitly asks the assistant to remember something.
/// </summary>
[Route("api/me/memories")]
[Authorize]
public sealed class MemoriesController : ApiControllerBase
{
    [HttpGet(Name = "ListMyMemories")]
    [ProducesResponseType<IReadOnlyList<MemoryItem>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListAsync(
        [FromServices] IQueryHandler<ListMyMemoriesQuery, IReadOnlyList<MemoryItem>> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ListMyMemoriesQuery(), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpDelete("{id:guid}", Name = "DeleteMyMemory")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteAsync(
        Guid id, [FromServices] ICommandHandler<DeleteMyMemoryCommand> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new DeleteMyMemoryCommand(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : NoContent();
    }
}
