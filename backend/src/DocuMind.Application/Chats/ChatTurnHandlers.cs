using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Contracts.Memories;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Contracts.Tools;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Chats;

/// <summary>
/// Everything before the AI call (spec 5.1 steps 2 and 4): the chat must be the caller's own, the question is saved first (so a
/// failure later never loses it), and the request context is built from the caller's own data only: the folders they may read
/// (ids and names), their name, department and language, their memories, and the summary and un-summarised messages of THIS chat.
/// Nothing secret goes in it: no token, no email.
/// </summary>
public sealed class StartChatTurnCommandHandler(
    ICurrentUser currentUser,
    IAppDbContext db,
    IReadableFolders readableFolders,
    IUserMemories memories,
    IUserDirectory users,
    IContextTokens contextTokens,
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
        // One list gives both the ids and the names, so they can never disagree about what the caller may read.
        var readable = (await readableFolders.GetReadableFoldersAsync(userId, role, cancellationToken)).OrderBy(f => f.Id).ToList();
        var allowedFoldersTruncated = readable.Count > ChatLimits.MaxAllowedFolders;
        var allowedFolders = readable.Take(ChatLimits.MaxAllowedFolders).ToList();

        var userMemories = await memories.ListAsync(userId, cancellationToken);

        // Every message of this chat that the summary does not cover (the oldest SummarizedMessageCount by CreatedAt, Id are covered),
        // newest 20 at most, then oldest first. Read BEFORE the new question is added.
        var total = await db.ChatMessages.CountAsync(m => m.ChatId == chat.Id, cancellationToken);
        var waiting = Math.Max(0, total - chat.SummarizedMessageCount);
        var uncovered = Math.Min(ChatLimits.MaxHistoryMessages, waiting);
        var recent = uncovered == 0
            ? new List<ChatMessage>()
            : await db.ChatMessages
                .Where(m => m.ChatId == chat.Id)
                .OrderByDescending(m => m.CreatedAt)
                .ThenByDescending(m => m.Id)
                .Take(uncovered)
                .ToListAsync(cancellationToken);
        recent.Reverse();

        // The tools this role may use, and a token for them only when there is one to use (spec 5.2). The token says who asks and in which
        // chat; the role is NOT in it: every tool call reads the user's role and folders from the database again.
        var allowedTools = ToolCatalog.AllowedFor(role);
        var contextToken = allowedTools.Count > 0 ? contextTokens.Issue(userId, chat.Id).Value : null;

        var now = clock.UtcNow;
        var userMessage = ChatMessage.FromUser(chat.Id, question, now);
        db.ChatMessages.Add(userMessage);
        if (total == 0)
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
            allowedFolders.Select(f => f.Id).ToList(),
            Folders: allowedFolders.Select(f => new AiChatFolder(f.Id, f.Name)).ToList(),
            AllowedTools: [.. allowedTools],
            Memories: userMemories.Select(m => new AiChatMemory(m.Id, m.Text)).ToList(),
            new AiChatHistory(
                Summary: chat.HistorySummary,
                recent.Select(m => new AiChatHistoryMessage(m.Role == ChatRole.User ? "user" : "assistant", m.Content)).ToList()),
            ContextToken: contextToken);

        // The AI service counts what it covers from the first message it was sent, so the turn remembers what came before that.
        return new ChatTurn(chat.Id, now, request, allowedFoldersTruncated, chat.SummarizedMessageCount, waiting - uncovered);
    }
}

/// <summary>
/// The end of a turn: the assistant message, the audit row and, for an answered turn, the memory the AI service asked for and the new
/// history summary are saved by ONE save, so either all exist or none does. The memory goes through the memory rules again (the AI
/// service is trusted, not blindly) and the summary through the chat's own rules. The audit row holds ids, counts, flags and timings,
/// never the question, the answer, a memory or a summary (ADR-012: ids, counts and flags only); a memory's fate is the flag
/// <c>memory_saved</c> or <c>memory_not_saved</c>.
/// </summary>
public sealed class CompleteChatTurnCommandHandler(ICurrentUser currentUser, IAppDbContext db, IAuditTrail audit, IUserMemories memories, IClock clock)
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

        // The flags the chat adds come FIRST: the audit column cuts the list at 500 characters, and these must not be what it cuts.
        var flags = new List<string>();

        // The caller's own chat only. If it was deleted while the answer was being written there is nothing to attach the message
        // to, but the audit row is still written: it has no foreign key on purpose.
        var chat = command.AnswerText is null
            ? null
            : await db.Chats.FirstOrDefaultAsync(c => c.Id == command.ChatId && c.UserId == userId, cancellationToken);
        if (chat is not null && command.AnswerText is not null)
        {
            // Counted before the assistant message is added: the summary can only stand for messages that already exist.
            var held = command.Outcome == ChatTurnOutcome.Answered && command.Summary is not null
                ? await db.ChatMessages.CountAsync(m => m.ChatId == chat.Id, cancellationToken)
                : 0;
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

            if (command.Outcome == ChatTurnOutcome.Answered)
            {
                if (command.MemoryText is not null)
                {
                    var staged = await memories.StageAsync(userId, command.MemoryText, cancellationToken);
                    flags.Add(staged == MemoryStageResult.Saved ? GuardrailFlagNames.MemorySaved : GuardrailFlagNames.MemoryNotSaved);
                }

                if (command.Summary is not null)
                {
                    // The new count is the one the turn started from plus what it skipped plus what the summary covers. A command whose
                    // base differs from the chat's current count is ignored. Within one request the chat is the same tracked instance
                    // Start loaded, so this does not guard against another request: across concurrent turns of one chat the last writer
                    // wins (no concurrency token on purpose: a conflict would fail a whole turn). Text and count are always written
                    // together, so they stay consistent with each other. Never more than the chat holds: a larger count would hide
                    // future messages for good.
                    var from = command.SummaryBase ?? chat.SummarizedMessageCount;
                    var covers = Math.Min(command.SummaryCoversMessages, held - from - command.SkippedMessages);
                    if (chat.SummarizedMessageCount == from && covers > 0)
                    {
                        chat.ApplySummary(command.Summary, command.SkippedMessages + covers, now);
                    }
                }
            }
        }

        flags.AddRange(command.GuardrailFlags);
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
                flags.Count == 0 ? null : string.Join(',', flags.Distinct()),
                command.ToolCallsJson)));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Nothing of this turn was committed, so nothing staged for it may stay tracked: the abort path saves with this same
            // context and would otherwise persist the memory and the summary under its own audit row.
            db.ClearChangeTracker();
            throw;
        }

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
