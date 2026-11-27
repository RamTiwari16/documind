namespace DocuMind.Application.Contracts.Tools;

/// <summary>A freshly issued token. <see cref="Value"/> is a secret for the AI service's next few tool calls: it goes into the chat request and nowhere else.</summary>
public sealed record ContextToken(string Value, DateTimeOffset ExpiresAt)
{
    // The default would print Value, a secret: a log line or a failure message must never show it.
    public override string ToString() => $"ContextToken {{ ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>
/// What a valid token says: WHO asked and in WHICH chat, and when it stops being valid. It says nothing about what the user may do: the
/// tool endpoint reads the user's current role and folders from the database on every call.
/// </summary>
/// <param name="TokenId">The token's own id (<c>jti</c>): the key of the per-token call cap.</param>
public sealed record ContextTokenClaims(Guid UserId, Guid ChatId, string TokenId, DateTimeOffset ExpiresAt);

/// <summary>
/// The short-lived token the AI service forwards, untouched, to <c>POST /internal/tools/{name}</c> (spec 5.2). Only .NET issues and
/// validates it: it has its own signing key and its own audience, so it is never accepted as an access token and an access token is
/// never accepted as a context token.
/// </summary>
public interface IContextTokens
{
    /// <summary>A token for this user in this chat, valid for at most two minutes.</summary>
    ContextToken Issue(Guid userId, Guid chatId);

    /// <summary>The claims of a valid token, or null for anything else (expired, forged, wrong key or audience, too long-lived, incomplete). Never throws for bad input.</summary>
    Task<ContextTokenClaims?> ValidateAsync(string? token, CancellationToken cancellationToken);
}
