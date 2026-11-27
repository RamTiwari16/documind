using System.Text;
using System.Text.Json;
using DocuMind.Application.Chats;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Chats;

/// <summary>
/// Writes the events of an answer as server-sent events, one <c>event: name</c> and one-line <c>data: json</c> per event, and flushes
/// after every one so each token reaches the client the moment it exists (spec 4.2, ADR-010). The headers say what proxies need to
/// hear: <c>no-store</c>, and <c>X-Accel-Buffering: no</c> for nginx. There is no response compression anywhere in the pipeline, which
/// would hold events back.
/// A client that goes away ends the loop quietly: that is normal, not a fault (the stream's own cleanup audits the aborted turn).
/// </summary>
internal sealed class ServerSentEventsResult(IAsyncEnumerable<AiChatEvent> events) : IActionResult
{
    private static readonly JsonSerializerOptions DataOptions = new(JsonSerializerDefaults.Web);

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        var response = http.Response;
        var aborted = http.RequestAborted;

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        try
        {
            // No explicit StartAsync: the first event is already waiting (the stream handler read it before returning), so the headers
            // go out with it. Enumerating FIRST also means the stream's own cleanup (the audit of an aborted turn, closing the upstream
            // call) always runs, even when writing the very first event fails because the client has already gone.
            await foreach (var chatEvent in events.WithCancellation(aborted))
            {
                await response.Body.WriteAsync(Frame(chatEvent), aborted);
                await response.Body.FlushAsync(aborted);
            }
        }
        catch (Exception exception) when (aborted.IsCancellationRequested && exception is OperationCanceledException or IOException)
        {
            // The client went away.
        }
    }

    /// <summary>One event as it goes on the wire. The JSON is one line: the serializer escapes every line break.</summary>
    internal static byte[] Frame(AiChatEvent chatEvent) =>
        Encoding.UTF8.GetBytes($"event: {NameOf(chatEvent)}\ndata: {JsonSerializer.Serialize(chatEvent, chatEvent.GetType(), DataOptions)}\n\n");

    private static string NameOf(AiChatEvent chatEvent) => chatEvent switch
    {
        AiMetaEvent => AiChatEventNames.Meta,
        AiTokenEvent => AiChatEventNames.Token,
        AiCitationsEvent => AiChatEventNames.Citations,
        AiDoneEvent => AiChatEventNames.Done,
        AiErrorEvent => AiChatEventNames.Error,
        AiToolEvent => AiChatEventNames.Tool,
        _ => throw new InvalidOperationException($"{chatEvent.GetType().Name} is not an event of the chat contract."),
    };
}
