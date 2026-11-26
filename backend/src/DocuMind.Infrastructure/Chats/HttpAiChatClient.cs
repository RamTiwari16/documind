using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Domain.Chats;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Chats;

/// <summary>
/// Calls <c>POST /v1/chat</c> of the AI service and reads its server-sent events (spec 4.2, ADR-010). The call is NOT inside any
/// retry or total-timeout pipeline: it answers with <c>ResponseHeadersRead</c>, so the first event is available as soon as it is sent,
/// and a retry after streaming had started would repeat words the user has already read. What IS bounded: the silence between
/// events (<see cref="AiServiceOptions.StreamIdleTimeout"/>) and, so that a stream which never pauses cannot go on for ever, the
/// bytes (<see cref="AiServiceOptions.MaxStreamBytes"/>), the number of events (<see cref="AiServiceOptions.MaxEvents"/>) and the
/// duration (<see cref="AiServiceOptions.MaxTurnDuration"/>) of one turn. Passing any of those three is an
/// <see cref="AiChatProtocolException"/>: the service is not behaving, and the upstream call is closed.
/// A failure before the first event is an <see cref="AiChatUnavailableException"/>, so the controller can still answer with a 502.
/// What the logs get is the kind of failure (a status code, an exception type), never text from the question or the answer.
/// </summary>
public sealed partial class HttpAiChatClient(HttpClient http, IOptions<AiServiceOptions> options, ILogger<HttpAiChatClient> logger)
    : IAiChatClient
{
    public const string ApiKeyHeader = "X-Internal-Api-Key";
    public const string CorrelationHeader = "X-Correlation-Id";

    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.Web);

    // A null where the contract says there is a value is a broken contract. A field that is MISSING is caught by Validate below.
    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true };

    public async IAsyncEnumerable<AiChatEvent> StreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var idleTimeout = settings.StreamIdleTimeout;

        // Two clocks: the whole turn (however steadily events arrive) and the silence between two events.
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        turn.CancelAfter(settings.MaxTurnDuration);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(turn.Token);

        using var response = await OpenAsync(request, idle, turn, idleTimeout, cancellationToken);
        await using var body = new LimitedReadStream(await response.Content.ReadAsStreamAsync(cancellationToken), settings.MaxStreamBytes);
        await using var events = SseParser.Create(body).EnumerateAsync(idle.Token).GetAsyncEnumerator(idle.Token);

        var received = 0;
        while (true)
        {
            AiChatEvent? next;
            try
            {
                idle.CancelAfter(idleTimeout);
                if (!await events.MoveNextAsync())
                {
                    yield break;
                }

                idle.CancelAfter(Timeout.InfiniteTimeSpan);

                // Every event counts, the ones that are skipped and the empty ones too: they must not keep the idle timer alive for ever.
                if (++received > settings.MaxEvents)
                {
                    LogTooMany();
                    throw new AiChatProtocolException($"The AI service sent more than the {settings.MaxEvents} events one answer may have.");
                }

                next = Parse(events.Current);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw Silent(turn);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                LogCut(exception.GetType().Name);
                throw new AiChatUnavailableException("The connection to the AI service was lost.", innerException: exception);
            }

            if (next is not null)
            {
                yield return next;
            }
        }
    }

    /// <summary>
    /// What a cancellation that the caller did not ask for means: the turn ran past its deadline (a protocol failure: the answer
    /// service is not behaving) or the service went silent (an unavailable failure with the timeout flag).
    /// </summary>
    private Exception Silent(CancellationTokenSource turn)
    {
        if (turn.IsCancellationRequested)
        {
            LogTooLong();
            return new AiChatProtocolException("The answer took longer than one turn may.");
        }

        LogSilent();
        return new AiChatUnavailableException("The AI service went silent.", isTimeout: true);
    }

    private async Task<HttpResponseMessage> OpenAsync(
        AiChatRequest request, CancellationTokenSource idle, CancellationTokenSource turn, TimeSpan idleTimeout, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/chat")
        {
            Content = JsonContent.Create(request, options: WriteOptions),
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        message.Headers.Add(ApiKeyHeader, options.Value.InternalApiKey);
        message.Headers.Add(CorrelationHeader, request.CorrelationId);

        HttpResponseMessage response;
        try
        {
            idle.CancelAfter(idleTimeout);
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Silent(turn);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            LogUnreachable(exception.GetType().Name);
            throw new AiChatUnavailableException("The AI service could not be reached.", innerException: exception);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            LogRefused(status);
            throw new AiChatUnavailableException($"The AI service answered with status {status}.");
        }

        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            response.Dispose();
            LogNotAStream();
            throw new AiChatUnavailableException("The AI service did not answer with an event stream.");
        }

        return response;
    }

    /// <summary>The event, or null for an event this version does not know (the contract may grow: skipped).</summary>
    private static AiChatEvent? Parse(SseItem<string> item) => item.EventType switch
    {
        AiChatEventNames.Meta => Read<AiMetaEvent>(item, e => e.Intent is not null && e.Model is not null && e.TemplateVersion is not null),
        AiChatEventNames.Token => Read<AiTokenEvent>(item, e => e.Text is not null),
        AiChatEventNames.Citations => Read<AiCitationsEvent>(item, e => e.Citations is not null && e.Citations.All(IsComplete)),
        AiChatEventNames.Done => Read<AiDoneEvent>(item, e => e.GuardrailFlags is not null && e.GuardrailFlags.All(flag => flag is not null)),
        AiChatEventNames.Error => Read<AiErrorEvent>(item, e => e.Code is not null && e.Message is not null),
        AiChatEventNames.Tool => Read<AiToolEvent>(item, e => e.Name is not null && e.Status is not null),
        AiChatEventNames.Memory => ReadMemory(item),
        AiChatEventNames.Summary => ReadSummary(item),
        _ => null,
    };

    /// <summary>The longest <c>memory</c> text read, in UTF-16 units. The Memories module refuses anything over 200 and flags it.</summary>
    internal const int MaxMemoryLength = ChatLimits.MaxMemoryEventLength;

    /// <summary>The longest <c>summary</c> text read (the chat keeps at most this much).</summary>
    internal const int MaxSummaryLength = Chat.MaxSummaryLength;

    /// <summary>
    /// An over-long memory is dropped (null: skipped like an unknown event), not a failure: it arrives after the answer was streamed, and
    /// plan N4 says an over-long summary or memory is ignored. A text that is missing is not the contract and still fails.
    /// </summary>
    private static AiMemoryEvent? ReadMemory(SseItem<string> item)
    {
        var memory = Read<AiMemoryEvent>(item, e => e.Text is not null);
        return memory.Text.Length <= MaxMemoryLength ? memory : null;
    }

    /// <summary>
    /// <c>coversMessages</c> is required (a missing one would read as 0) and not negative: that is the contract and breaking it fails.
    /// An over-long text is dropped like an over-long memory.
    /// </summary>
    private static AiSummaryEvent? ReadSummary(SseItem<string> item)
    {
        var wire = Read<SummaryWire>(item, e => e.Text is not null && e.CoversMessages is >= 0);
        return wire.Text!.Length <= MaxSummaryLength ? new AiSummaryEvent(wire.Text, wire.CoversMessages!.Value) : null;
    }

    private sealed record SummaryWire(string? Text, int? CoversMessages) : AiChatEvent;

    /// <summary>The longest file name a document can have (Document.MaxFileNameLength is 255; a little room for the path-less ".pdf").</summary>
    internal const int MaxFileNameLength = 260;

    private static bool IsComplete(AiCitation citation) =>
        citation is { FileName: { Length: > 0 and <= MaxFileNameLength }, N: > 0 } && citation.DocumentId != Guid.Empty;

    /// <summary>Reads one event and checks that every field the contract requires is there (a missing field deserialises as null or 0).</summary>
    private static T Read<T>(SseItem<string> item, Func<T, bool> hasRequiredFields)
        where T : AiChatEvent
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(item.Data, ReadOptions);
            return value is not null && hasRequiredFields(value)
                ? value
                : throw new AiChatProtocolException($"The '{item.EventType}' event does not match the contract.");
        }
        catch (JsonException exception)
        {
            // The data is not logged or kept: it may hold text from an answer.
            throw new AiChatProtocolException($"The '{item.EventType}' event does not match the contract.", exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The AI service could not be reached ({Reason}).")]
    private partial void LogUnreachable(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The AI service answered a chat request with status {Status}.")]
    private partial void LogRefused(int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The AI service did not answer a chat request with an event stream.")]
    private partial void LogNotAStream();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The AI service went silent for longer than the allowed idle time.")]
    private partial void LogSilent();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stream from the AI service was cut ({Reason}).")]
    private partial void LogCut(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The AI service sent more events than one answer may have.")]
    private partial void LogTooMany();

    [LoggerMessage(Level = LogLevel.Warning, Message = "An answer from the AI service ran past the longest time one turn may take.")]
    private partial void LogTooLong();
}
