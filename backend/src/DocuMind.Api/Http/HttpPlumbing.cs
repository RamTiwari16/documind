using System.Security.Claims;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Contracts.Identity;
using Serilog.Context;

namespace DocuMind.Api.Http;

/// <summary>An area of endpoints. Registered in DI and mapped by Program, so tests can add their own test-only endpoints.</summary>
public interface IEndpointModule
{
    void Map(IEndpointRouteBuilder app);
}

/// <summary>The caller, read from the validated access token's claims (never from the request body or query).</summary>
internal sealed class CurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public Guid? UserId => Guid.TryParse(Principal?.FindFirstValue("sub"), out var id) ? id : null;

    public Role? Role => RoleNames.TryParse(Principal?.FindFirstValue("role"), out var role) ? role : null;
}

internal sealed class CorrelationContext(IHttpContextAccessor accessor) : ICorrelationContext
{
    public string? CorrelationId => accessor.HttpContext?.Items[CorrelationIdMiddleware.ItemKey] as string;
}

/// <summary>
/// Reads or creates the correlation id (spec 7), echoes it on the response and puts it on every log line of the request.
/// A client-supplied value is only accepted when it is short and made of safe characters, so it cannot inject log lines
/// or response headers.
/// </summary>
internal sealed partial class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-Id";
    public const string ItemKey = "DocuMind.CorrelationId";

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex Safe();

    public async Task InvokeAsync(HttpContext context)
    {
        var supplied = context.Request.Headers[HeaderName].ToString();
        var id = Safe().IsMatch(supplied) ? supplied : Guid.NewGuid().ToString("N");

        context.Items[ItemKey] = id;
        context.Response.Headers[HeaderName] = id;

        using (LogContext.PushProperty("CorrelationId", id))
        {
            await next(context);
        }
    }
}
