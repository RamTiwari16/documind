namespace DocuMind.Application.Chats;

/// <summary>
/// The AI service as the chat sees it (spec 4.5, ADR-010). The implementation talks HTTP and server-sent events; tests replace it
/// with a scripted fake. It is deliberately NOT behind any retry or total-timeout policy: once the first token is out, a retry
/// would repeat words the user has already read.
/// </summary>
public interface IAiChatClient
{
    /// <summary>
    /// Sends the request and returns the events of the answer in order. Nothing is sent until the first element is asked for.
    /// A failure before the first event (the service is down, refuses the key, answers with an error status) throws
    /// <see cref="AiChatUnavailableException"/> from the first <c>MoveNextAsync</c>, so the caller can still answer with an HTTP
    /// status; a cut stream throws it later. Data that is not the contract throws <see cref="AiChatProtocolException"/>.
    /// Stopping early (or cancelling) closes the upstream call.
    /// </summary>
    IAsyncEnumerable<AiChatEvent> StreamAsync(AiChatRequest request, CancellationToken cancellationToken);
}

public interface IChatSettings
{
    /// <summary>The most chats one user may have at once (<c>Chats:MaxPerUser</c>).</summary>
    int MaxChatsPerUser { get; }
}

/// <summary>The AI service could not be reached, answered with an error status, ran into a timeout, or the stream was cut.</summary>
public sealed class AiChatUnavailableException : Exception
{
    public AiChatUnavailableException(string message, bool isTimeout = false, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTimeout = isTimeout;
    }

    /// <summary>The service was reachable but silent for too long (the answer is <c>llm_timeout</c>, not <c>llm_unavailable</c>).</summary>
    public bool IsTimeout { get; }
}

/// <summary>The AI service sent something that is not the contract (an event that cannot be read, a field that is missing).</summary>
public sealed class AiChatProtocolException : Exception
{
    public AiChatProtocolException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The request body of <c>POST /v1/chat</c> (spec 4.5). Names serialise as camelCase.</summary>
/// <param name="CorrelationId">The id that follows the request through every service (spec 7).</param>
/// <param name="AllowedFolderIds">The folders the user may read. An empty list means nothing, never everything.</param>
/// <param name="AllowedTools">Always empty until M6.</param>
/// <param name="Memories">Always empty until M5.</param>
/// <param name="ContextToken">Always null until M6.</param>
public sealed record AiChatRequest(
    Guid ChatId,
    string CorrelationId,
    string Question,
    AiChatUser User,
    IReadOnlyList<Guid> AllowedFolderIds,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<AiChatMemory> Memories,
    AiChatHistory History,
    string? ContextToken);

/// <summary>What the prompt may say about the user: name, role, department and language. Never an email, a token or a secret.</summary>
public sealed record AiChatUser(Guid Id, string Name, string Role, string Department, string Language);

public sealed record AiChatMemory(Guid Id, string Text);

/// <param name="Summary">The summary of the older part of the conversation. Always null until M5.</param>
/// <param name="Messages">The last messages of THIS chat, oldest first.</param>
public sealed record AiChatHistory(string? Summary, IReadOnlyList<AiChatHistoryMessage> Messages);

/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
public sealed record AiChatHistoryMessage(string Role, string Content);

/// <summary>The names of the events on the wire. Used by the reader of the AI service's stream and by the writer of ours.</summary>
public static class AiChatEventNames
{
    public const string Meta = "meta";
    public const string Token = "token";
    public const string Citations = "citations";
    public const string Done = "done";
    public const string Error = "error";
}

/// <summary>The error codes the AI service sends (spec plan M3 contract) and the ones the chat adds itself.</summary>
public static class AiChatErrorCodes
{
    public const string LlmUnavailable = "llm_unavailable";
    public const string LlmTimeout = "llm_timeout";
    public const string AnswerBlocked = "answer_blocked";
    public const string CanaryLeaked = "canary_leaked";
    public const string InternalError = "internal_error";
}

/// <summary>The guardrail flags the chat acts on. The AI service may send others: they are recorded, not interpreted.</summary>
public static class GuardrailFlagNames
{
    public const string NoRelevantChunks = "no_relevant_chunks";

    /// <summary>The model's safety filter blocked the request and the AI service answered with its fixed polite refusal.</summary>
    public const string Refused = "llm_safety_blocked";
}

/// <summary>One event of an answer. The same types travel from the AI service to the chat and from the chat to the client.</summary>
public abstract record AiChatEvent;

public sealed record AiMetaEvent(string Intent, string Model, string TemplateVersion) : AiChatEvent;

/// <param name="Text">Already passed through the output filter of the AI service.</param>
public sealed record AiTokenEvent(string Text) : AiChatEvent;

/// <summary>Only the chunks the answer actually cited, in order of first citation.</summary>
public sealed record AiCitationsEvent(IReadOnlyList<AiCitation> Citations) : AiChatEvent;

/// <param name="N">The number of the retrieved chunk the answer cites as <c>[n]</c>.</param>
public sealed record AiCitation(int N, Guid DocumentId, string FileName, int Page);

public sealed record AiDoneEvent : AiChatEvent
{
    public required int TokensIn { get; init; }

    public required int TokensOut { get; init; }

    /// <summary>The fallback model (Ollama) answered instead of the main one.</summary>
    public required bool FallbackUsed { get; init; }

    public IReadOnlyList<string> GuardrailFlags { get; init; } = [];

    /// <summary>The saved assistant message. Set by the chat; the AI service does not send it.</summary>
    public Guid? MessageId { get; init; }
}

/// <summary>After streamed tokens an error means: discard what was streamed (the chat stores the fixed fallback text instead).</summary>
public sealed record AiErrorEvent(string Code, string Message) : AiChatEvent;
