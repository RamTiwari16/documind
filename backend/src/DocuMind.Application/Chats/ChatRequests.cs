using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Domain.Chats;

namespace DocuMind.Application.Chats;

public sealed record ChatSummary(Guid Id, string Title, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static ChatSummary For(Chat chat) => new(chat.Id, chat.Title, chat.CreatedAt, chat.UpdatedAt);
}

/// <summary>One message as its owner sees it. The assistant fields are absent (null) on a user message.</summary>
public sealed record ChatMessageItem(
    Guid Id,
    ChatRole Role,
    string Content,
    IReadOnlyList<AiCitation>? Citations,
    string? Intent,
    string? Model,
    string? TemplateVersion,
    int? TokensIn,
    int? TokensOut,
    bool FallbackUsed,
    DateTimeOffset CreatedAt);

/// <param name="Title">Optional. Blank means "New chat", which the first question replaces.</param>
[RequiresAuthentication]
public sealed record CreateChatCommand(string? Title);

[RequiresAuthentication]
public sealed record ListMyChatsQuery(int Page = 1, int PageSize = Paging.DefaultPageSize);

/// <summary>Messages of one chat, oldest first. Only the owner may ask: anybody else (Admin included) gets "not found".</summary>
[RequiresAuthentication]
public sealed record GetChatMessagesQuery(Guid ChatId, int Page = 1, int PageSize = Paging.MaxPageSize);

[RequiresAuthentication]
public sealed record DeleteChatCommand(Guid ChatId);

/// <summary>
/// Everything that happens before the AI service is called: ownership, the user's readable folders and context, the recent
/// messages of this chat, and saving the user's message. The result is what the AI call needs.
/// </summary>
[RequiresAuthentication]
public sealed record StartChatTurnCommand(Guid ChatId, string Content);

/// <summary>
/// What a finished (or broken off) turn leaves behind: the assistant message and the audit row, saved together. A null
/// <see cref="AnswerText"/> stores no assistant message (the client left, or the answer service was never reached).
/// </summary>
/// <param name="StartedAt">When the turn began, for the latency in the audit row.</param>
/// <param name="AnswerText">What the assistant message says: the streamed text, or the fixed fallback when the stream broke.</param>
/// <param name="ErrorCode">Why the turn failed or was blocked; one of the codes of <see cref="AiChatErrorCodes"/> (sanitised).</param>
/// <param name="BlockedDocumentIds">The cited documents that were missing or unreadable, for the audit row (ids only, never names).</param>
[RequiresAuthentication]
public sealed record CompleteChatTurnCommand(
    Guid ChatId,
    ChatTurnOutcome Outcome,
    DateTimeOffset StartedAt,
    string? AnswerText,
    IReadOnlyList<AiCitation> Citations,
    string? Intent,
    string? Model,
    string? TemplateVersion,
    int? TokensIn,
    int? TokensOut,
    bool FallbackUsed,
    IReadOnlyList<string> GuardrailFlags,
    string? ErrorCode,
    IReadOnlyList<Guid>? BlockedDocumentIds = null);

/// <summary>The one request of the streaming use case: ask a question in a chat and get the answer as events.</summary>
[RequiresAuthentication]
public sealed record SendChatMessageRequest(Guid ChatId, string Content);

/// <summary>How a turn ended. The audit action and outcome follow from it (see <see cref="CompleteChatTurnCommandHandler"/>).</summary>
public enum ChatTurnOutcome
{
    Answered,
    NoRelevantChunks,
    Refused,

    /// <summary>The AI service itself refused to release the answer (output filter, canary).</summary>
    AnswerBlocked,

    /// <summary>The AI service cited a document the caller may not read: the chat stopped the answer.</summary>
    PermissionLeakBlocked,

    /// <summary>The AI service failed, timed out or broke off the stream.</summary>
    Failed,

    /// <summary>The client went away.</summary>
    Aborted,
}

/// <param name="MessageId">The saved assistant message; null when none was stored.</param>
public sealed record CompletedChatTurn(Guid? MessageId);

/// <summary>What <see cref="StartChatTurnCommand"/> hands to the AI call.</summary>
/// <param name="AllowedFoldersTruncated">The caller can read more folders than <see cref="ChatLimits.MaxAllowedFolders"/>, so the answer
/// could only draw on the first ones; the audit row says so (a user who finds documents "missing" has the explanation).</param>
public sealed record ChatTurn(Guid ChatId, DateTimeOffset StartedAt, AiChatRequest Request, bool AllowedFoldersTruncated);

/// <summary>Limits of the chat that the AI service's contract (and a sane server) impose.</summary>
public static class ChatLimits
{
    /// <summary>A question is at most this many characters (spec 5.1 step 3). The AI service enforces the same.</summary>
    public const int MaxQuestionLength = 2000;

    /// <summary>How many of the latest messages of a chat go to the AI service (spec 6.6).</summary>
    public const int HistoryWindow = 6;

    /// <summary>The AI service accepts at most this many allowed folders. A user who can read more gets the first ones: fail closed.</summary>
    public const int MaxAllowedFolders = 500;

    /// <summary>More than this much streamed text is not an answer but a runaway stream.</summary>
    public const int MaxAnswerLength = 20_000;

    /// <summary>More citations than this are not an answer either (the AI service retrieves a handful of chunks).</summary>
    public const int MaxCitations = 100;
}

internal static class ChatJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);
}
