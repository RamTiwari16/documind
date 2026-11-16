using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Chats;

/// <summary>
/// A user may keep at most <see cref="IChatSettings.MaxChatsPerUser"/> chats, so a signed-in user cannot fill the table by looping
/// this call. At the limit the answer is a 409 and nothing is deleted. Two creations that race can overshoot by a chat or two: the
/// limit protects the table from bloat, it is not a quota that must be exact.
/// </summary>
public sealed class CreateChatCommandHandler(ICurrentUser currentUser, IAppDbContext db, IClock clock, IChatSettings settings)
    : ICommandHandler<CreateChatCommand, ChatSummary>
{
    public async Task<Result<ChatSummary>> Handle(CreateChatCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure<ChatSummary>(CommonErrors.NotSignedIn);
        }

        if (await db.Chats.CountAsync(c => c.UserId == userId, cancellationToken) >= settings.MaxChatsPerUser)
        {
            return Result.Failure<ChatSummary>(ChatErrors.LimitReached);
        }

        var chat = Chat.Create(userId, command.Title, clock.UtcNow);
        db.Chats.Add(chat);
        await db.SaveChangesAsync(cancellationToken);
        return ChatSummary.For(chat);
    }
}

/// <summary>A chat is private: the list starts from the caller's own chats, so another user's chat can never be in it.</summary>
public sealed class ListMyChatsQueryHandler(ICurrentUser currentUser, IAppDbContext db)
    : IQueryHandler<ListMyChatsQuery, PagedResult<ChatSummary>>
{
    public async Task<Result<PagedResult<ChatSummary>>> Handle(ListMyChatsQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure<PagedResult<ChatSummary>>(CommonErrors.NotSignedIn);
        }

        var mine = db.Chats.AsNoTracking().Where(c => c.UserId == userId);
        var total = await mine.CountAsync(cancellationToken);
        var page = await mine
            .OrderByDescending(c => c.UpdatedAt)
            .ThenByDescending(c => c.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<ChatSummary>(page.Select(ChatSummary.For).ToList(), query.Page, query.PageSize, total);
    }
}

public sealed class GetChatMessagesQueryHandler(ICurrentUser currentUser, IAppDbContext db)
    : IQueryHandler<GetChatMessagesQuery, PagedResult<ChatMessageItem>>
{
    public async Task<Result<PagedResult<ChatMessageItem>>> Handle(GetChatMessagesQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure<PagedResult<ChatMessageItem>>(CommonErrors.NotSignedIn);
        }

        // Someone else's chat and a chat that does not exist look exactly alike, Admin included.
        if (!await db.Chats.AnyAsync(c => c.Id == query.ChatId && c.UserId == userId, cancellationToken))
        {
            return Result.Failure<PagedResult<ChatMessageItem>>(ChatErrors.NotFound);
        }

        var messages = db.ChatMessages.AsNoTracking().Where(m => m.ChatId == query.ChatId);
        var total = await messages.CountAsync(cancellationToken);
        var page = await messages
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<ChatMessageItem>(page.Select(ToItem).ToList(), query.Page, query.PageSize, total);
    }

    private static ChatMessageItem ToItem(ChatMessage message) => new(
        message.Id, message.Role, message.Content, ReadCitations(message.CitationsJson), message.Intent, message.Model,
        message.TemplateVersion, message.TokensIn, message.TokensOut, message.FallbackUsed, message.CreatedAt);

    private static List<AiCitation>? ReadCitations(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<AiCitation>>(json, ChatJson.Options);
        }
        catch (JsonException)
        {
            return null; // a row we wrote ourselves: if it is ever unreadable, the message is still worth showing
        }
    }
}

public sealed class DeleteChatCommandHandler(ICurrentUser currentUser, IAppDbContext db, IAuditTrail audit)
    : ICommandHandler<DeleteChatCommand>
{
    public async Task<Result> Handle(DeleteChatCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out _))
        {
            return Result.Failure(CommonErrors.NotSignedIn);
        }

        var chat = await db.Chats.FirstOrDefaultAsync(c => c.Id == command.ChatId && c.UserId == userId, cancellationToken);
        if (chat is null)
        {
            return Result.Failure(ChatErrors.NotFound);
        }

        // The messages go with the chat: the foreign key cascades in the database.
        db.Chats.Remove(chat);
        audit.Record(new AuditEntry(AuditActions.ChatDeleted, AuditOutcome.Success, userId, "Chat", chat.Id.ToString()));
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
