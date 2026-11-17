using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Audit;

[Route("api/admin/audit")]
[Authorize(Policies.RequireAdmin)]
public sealed class AuditController : ApiControllerBase
{
    [HttpGet(Name = "ListAuditLogs")]
    [ProducesResponseType<PagedResult<AuditLogItem>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListAsync(
        [FromServices] IQueryHandler<ListAuditLogsQuery, PagedResult<AuditLogItem>> handler,
        CancellationToken cancellationToken,
        [FromQuery] Guid? userId = null,
        [FromQuery] string? action = null,
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? to = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListAuditLogsQuery(userId, action, from, to, page, pageSize), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }
}
