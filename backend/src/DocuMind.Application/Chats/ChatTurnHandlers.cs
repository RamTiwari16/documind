using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Chats;

/// <summary>
/// Everything before the AI call (spec 5.1 steps 2 and 4): the chat must be the caller's own, the question is saved first (so a
/// failure later never loses it), and the request context is built from the caller's own data only: the folders they may read,
/// their name, department and language, and the last messages of THIS chat. Nothing secret goes in it: no token, no email.
/// </summary>
public sealed class StartChatTurnCommandHandler(
    ICurrentUser currentUser,
    IAppDbContext db,
    IReadableFolders readableFolders,
    IUserDirectory users,
    IClock clock,
    ICorrelationContext correlation) : ICommandHandler<StartChatTurnCommand, ChatTurn>
{
    public async Task<Result<ChatTurn>> Handle(StartChatTurnCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<ChatTurn>(CommonErrors.NotSignedIn);
        }

        // Someone else's chat is "not found", Admin included: a chat is private.
        var chat = await db.Chats.FirstOrDefaultAsync(c => c.Id == command.ChatId && c.UserId == userId, cancellationToken);
        if (chat is null)
        {
            return Result.Failure<ChatTurn>(ChatErrors.NotFound);
        }

        var user = await users.GetContextAsync(userId, cancellationToken);
        if (user is null)
        {
            return Result.Failure<ChatTurn>(CommonErrors.NotSignedIn); // a valid token for a user that no longer exists
        }

        var question = command.Content.Trim();
        // In a fixed order, so the same user always gets the same first folders when they can read more than the AI service takes.
        var readable = (await readableFolders.GetReadableFolderIdsAsync(userId, role, cancellationToken)).Order().ToList();
        var allowedFoldersTruncated = readable.Count > ChatLimits.MaxAllowedFolders;
        var allowedFolders = readable.Take(ChatLimits.MaxAllowedFolders).ToList();

        // The newest messages of this chat only, then oldest first. Read BEFORE the new question is added.
        var recent = await db.ChatMessages
            .Where(m => m.ChatId == chat.Id)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(ChatLimits.HistoryWindow)
            .ToListAsync(cancellationToken);
        recent.Reverse();

        var now = clock.UtcNow;
        var userMessage = ChatMessage.FromUser(chat.Id, question, now);
        db.ChatMessages.Add(userMessage);
        if (recent.Count == 0)
        {
            chat.NameAfterFirstQuestion(question);
        }

        chat.Touch(now);
        await db.SaveChangesAsync(cancellationToken);

        var request = new AiChatRequest(
            chat.Id,
            correlation.CorrelationId ?? Guid.NewGuid().ToString("N"),
            question,
            new AiChatUser(user.Id, user.DisplayName, RoleNames.ToName(role), user.Department, user.Language),
            allowedFolders,
            AllowedTools: [],
            Memories: [],
            new AiChatHistory(
                Summary: null,
                recent.Select(m => new AiChatHistoryMessage(m.Role == ChatRole.User ? "user" : "assistant", m.Content)).ToList()),
            ContextToken: null);

        return new ChatTurn(chat.Id, now, request, allowedFoldersTruncated);
    }
}

/// <summary>
/// The end of a turn: the assistant message and the audit row are saved by ONE save, so either both exist or neither does.
/// The audit row holds ids, counts, flags and timings, never the question or the answer (ADR-012: no PII masking until M5).
/// </summary>
public sealed class CompleteChatTurnCommandHandler(ICurrentUser currentUser, IAppDbContext db, IAuditTrail audit, IClock clock)
    : ICommandHandler<CompleteChatTurnCommand, CompletedChatTurn>
{
    private const int MaxBlockedIds = 10;

    public async Task<Result<CompletedChatTurn>> Handle(CompleteChatTurnCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure<CompletedChatTurn>(CommonErrors.NotSignedIn);
        }

        var now = clock.UtcNow;
        ChatMessage? message = null;

        // The caller's own chat only. If it was deleted while the answer was being written there is nothing to attach the message
        // to, but the audit row is still written: it has no foreign key on purpose.
        var chat = command.AnswerText is null
            ? null
            : await db.Chats.FirstOrDefaultAsync(c => c.Id == command.ChatId && c.UserId == userId, cancellationToken);
        if (chat is not null && command.AnswerText is not null)
        {
            message = ChatMessage.FromAssistant(
                chat.Id,
                command.AnswerText,
                command.Citations.Count == 0 ? null : JsonSerializer.Serialize(command.Citations, ChatJson.Options),
                command.Intent,
                command.Model,
                command.TemplateVersion,
                command.TokensIn,
                command.TokensOut,
                command.FallbackUsed,
                now);
            db.ChatMessages.Add(message);
            chat.Touch(now);
        }

        var sources = command.Citations.Select(c => c.DocumentId).Distinct().ToList();
        var (action, outcome) = Classify(command.Outcome);
        var details = $"chat={command.ChatId};sources={sources.Count}"
            + (command.ErrorCode is null ? string.Empty : $";error={command.ErrorCode}")
            + (command.BlockedDocumentIds is { Count: > 0 } blocked ? $";blocked={string.Join(',', blocked.Take(MaxBlockedIds))}" : string.Empty);
        audit.Record(new AuditEntry(
            action,
            outcome,
            userId,
            "Chat",
            command.ChatId.ToString(),
            details,
            new AuditAiDetails(
                command.Intent,
                command.Model,
                command.TemplateVersion,
                sources.Count == 0 ? null : JsonSerializer.Serialize(sources, ChatJson.Options),
                command.TokensIn,
                command.TokensOut,
                LatencyMs(command.StartedAt, now),
                command.GuardrailFlags.Count == 0 ? null : string.Join(',', command.GuardrailFlags))));

        await db.SaveChangesAsync(cancellationToken);
        return new CompletedChatTurn(message?.Id);
    }

    private static (string Action, AuditOutcome Outcome) Classify(ChatTurnOutcome outcome) => outcome switch
    {
        ChatTurnOutcome.Answered => (AuditActions.ChatMessageAnswered, AuditOutcome.Success),
        ChatTurnOutcome.NoRelevantChunks => (AuditActions.ChatNoRelevantChunks, AuditOutcome.Success),
        ChatTurnOutcome.Refused => (AuditActions.ChatMessageRefused, AuditOutcome.Denied),
        ChatTurnOutcome.AnswerBlocked => (AuditActions.ChatAnswerBlocked, AuditOutcome.Denied),
        ChatTurnOutcome.PermissionLeakBlocked => (AuditActions.ChatPermissionLeakBlocked, AuditOutcome.Denied),
        ChatTurnOutcome.Failed => (AuditActions.ChatMessageFailed, AuditOutcome.Failure),
        ChatTurnOutcome.Aborted => (AuditActions.ChatMessageAborted, AuditOutcome.Failure),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown turn outcome."),
    };

    private static int LatencyMs(DateTimeOffset startedAt, DateTimeOffset now) =>
        (int)Math.Clamp((now - startedAt).TotalMilliseconds, 0, int.MaxValue);
}
