using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Chats;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Chats;

/// <summary>Whether a chat is somebody's own (the tool endpoint binds a token to one user and one chat).</summary>
public sealed class ChatOwnership(IAppDbContext db) : IChatOwnership
{
    public Task<bool> OwnsAsync(Guid userId, Guid chatId, CancellationToken cancellationToken) =>
        db.Chats.AnyAsync(chat => chat.Id == chatId && chat.UserId == userId, cancellationToken);
}
