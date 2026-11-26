namespace DocuMind.Application.Contracts.Chats;

/// <summary>What other modules (Tools) may ask the Chat module: whether a chat is somebody's own. A chat is private: nobody else's counts, an Admin's included.</summary>
public interface IChatOwnership
{
    Task<bool> OwnsAsync(Guid userId, Guid chatId, CancellationToken cancellationToken);
}
