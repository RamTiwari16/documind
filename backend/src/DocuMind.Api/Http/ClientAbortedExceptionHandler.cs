using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;

namespace DocuMind.Api.Http;

/// <summary>
/// A browser that cancels a request (Angular cancels in-flight calls) or a dropped mobile connection is normal, not a server
/// fault. When the client has gone, SQL Server's client library reports the cancelled command as a SqlException ("Operation
/// cancelled by user"), not as an OperationCanceledException, and EF Core wraps it (DbUpdateException, InvalidOperationException);
/// that used to surface as an Error log and a 500 that anybody could produce at will. Only a CANCELLATION (see
/// <see cref="DbCancellation"/>, which looks through the wrappers) is treated this way, and only while the request really was
/// aborted: a deadlock, a timeout or an outage that happens to coincide with an abort is still an error. Nothing from the
/// exception is logged (a database message can contain a clear key value such as an email).
/// </summary>
internal sealed partial class ClientAbortedExceptionHandler(ILogger<ClientAbortedExceptionHandler> logger) : IExceptionHandler
{
    /// <summary>Not an official status (nginx's "client closed request"): nobody receives it, it only labels the request log.</summary>
    public const int StatusClientClosedRequest = 499;

    public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!httpContext.RequestAborted.IsCancellationRequested || !DbCancellation.IsClientCancellation(exception))
        {
            return ValueTask.FromResult(false);
        }

        LogClientAborted();
        httpContext.Response.StatusCode = StatusClientClosedRequest;
        return ValueTask.FromResult(true);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The client went away mid-request; the database command it was waiting for was cancelled.")]
    private partial void LogClientAborted();
}
