using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;

namespace DocuMind.Api.Http;

/// <summary>
/// Two requests racing for the same row (two admins creating the same folder, a double-click, a deadlock victim) are a normal
/// outcome, not a server fault: the unique index or the concurrency check protected the data, and the caller can simply retry.
/// </summary>
internal sealed partial class ConflictExceptionHandler(ILogger<ConflictExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!DbConflict.IsConflict(exception))
        {
            return false;
        }

        LogLostRace(exception.GetType().Name);
        await ProblemMapping
            .Problem(StatusCodes.Status409Conflict, "Conflict", "Request.Conflict", "The data was changed by another request. Please try again.")
            .ExecuteAsync(httpContext);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A request lost a data race ({ExceptionType}); answered 409.")]
    private partial void LogLostRace(string exceptionType);
}
