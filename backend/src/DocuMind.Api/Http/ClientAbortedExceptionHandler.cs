using System.Data.Common;
using Microsoft.AspNetCore.Diagnostics;

namespace DocuMind.Api.Http;

/// <summary>
/// A browser that cancels a request (Angular cancels in-flight calls) or a dropped mobile connection is normal, not a server
/// fault. When the client has gone, SQL Server's client library reports the cancelled command as a SqlException ("Operation
/// cancelled by user"), not as an OperationCanceledException, and that used to surface as an Error log and a 500 that anybody
/// could produce at will. Only exceptions of the cancellation and database kinds are treated this way, and only while the
/// request really was aborted; anything else is still an error.
/// </summary>
internal sealed partial class ClientAbortedExceptionHandler(ILogger<ClientAbortedExceptionHandler> logger) : IExceptionHandler
{
    /// <summary>Not an official status (nginx's "client closed request"): nobody receives it, it only labels the request log.</summary>
    public const int StatusClientClosedRequest = 499;

    public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!httpContext.RequestAborted.IsCancellationRequested || exception is not (OperationCanceledException or DbException))
        {
            return ValueTask.FromResult(false);
        }

        LogClientAborted(exception);
        httpContext.Response.StatusCode = StatusClientClosedRequest;
        return ValueTask.FromResult(true);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The client went away mid-request; the exception raised meanwhile is not an error.")]
    private partial void LogClientAborted(Exception exception);
}
