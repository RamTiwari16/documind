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
    IReadOnlyList<Guid>? BlockedDocumentIds = null)
{
    /// <summary>The text the AI service asked to be saved as a memory (M5). Only an <see cref="ChatTurnOutcome.Answered"/> turn saves it.</summary>
    public string? MemoryText { get; init; }

    /// <summary>The new summary of the older messages (M5). Only an <see cref="ChatTurnOutcome.Answered"/> turn applies it.</summary>
    public string? Summary { get; init; }

    /// <summary>How many of the history messages that were SENT (counted from the first one sent) <see cref="Summary"/> stands for.</summary>
    public int SummaryCoversMessages { get; init; }

    /// <summary>
    /// <see cref="Chat.SummarizedMessageCount"/> as the turn saw it when it started. The summary is applied only if the chat still has
    /// exactly this count; null skips that check. Within a request the base is the value seen at the start; across concurrent requests
    /// of one chat the last writer wins (text and count are always written together, so they stay consistent with each other).
    /// </summary>
    public int? SummaryBase { get; init; }

    /// <summary>The un-summarised messages the turn did NOT send because of the cap (they are older than the ones sent).</summary>
    public int SkippedMessages { get; init; }

    /// <summary>The tools the turn used, as the <c>tool</c> events showed them (M6): <c>[{"tool","status"}]</c>. Recorded whatever the outcome; never text.</summary>
    public string? ToolCallsJson { get; init; }
}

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
/// <param name="SummaryBase">The chat's <see cref="Chat.SummarizedMessageCount"/> when the turn started.</param>
/// <param name="SkippedMessages">Un-summarised messages left out of the request because more than <see cref="ChatLimits.MaxHistoryMessages"/> were waiting.</param>
public sealed record ChatTurn(
    Guid ChatId,
    DateTimeOffset StartedAt,
    AiChatRequest Request,
    bool AllowedFoldersTruncated,
    int SummaryBase = 0,
    int SkippedMessages = 0);

/// <summary>Limits of the chat that the AI service's contract (and a sane server) impose.</summary>
public static class ChatLimits
{
    /// <summary>A question is at most this many characters (spec 5.1 step 3). The AI service enforces the same.</summary>
    public const int MaxQuestionLength = 2000;

    /// <summary>The most un-summarised messages of a chat that go to the AI service (its contract accepts 20); it uses the last 6 as the window.</summary>
    public const int MaxHistoryMessages = 20;

    /// <summary>The AI service keeps the last messages of the history as its live window; a summary never covers them.</summary>
    public const int LiveWindowMessages = 6;

    /// <summary>The longest <c>memory</c> text read from the AI service; the Memories module refuses anything over 200 and says so in the audit flags.</summary>
    public const int MaxMemoryEventLength = 500;

    /// <summary>The AI service accepts at most this many allowed folders. A user who can read more gets the first ones: fail closed.</summary>
    public const int MaxAllowedFolders = 500;

    /// <summary>More than this much streamed text is not an answer but a runaway stream.</summary>
    public const int MaxAnswerLength = 20_000;

    /// <summary>More citations than this are not an answer either (the AI service retrieves a handful of chunks).</summary>
    public const int MaxCitations = 100;

    /// <summary>The most <c>tool</c> events a turn passes on (three iterations send two each; a few more is generous). The rest are dropped.</summary>
    public const int MaxToolEvents = 12;

    /// <summary>The audit column of a turn's tool calls holds at most this many characters; twelve events of plain names fit with room to spare.</summary>
    public const int MaxToolCallsJsonLength = 1000;
}

internal static class ChatJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);
}
