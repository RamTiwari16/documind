using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Audit;

namespace DocuMind.Api.Audit;

internal sealed class AuditEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/audit", ListAsync)
            .RequireAuthorization(Policies.RequireAdmin)
            .WithName("ListAuditLogs");
    }

    private static async Task<IResult> ListAsync(
        IQueryHandler<ListAuditLogsQuery, PagedResult<AuditLogItem>> handler,
        CancellationToken cancellationToken,
        Guid? userId = null,
        string? action = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        int page = 1,
        int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListAuditLogsQuery(userId, action, from, to, page, pageSize), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }
}
