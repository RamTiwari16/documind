namespace DocuMind.Domain.Chats;

public enum ChatRole
{
    User = 1,
    Assistant = 2,
}

/// <summary>
/// One message of a chat. A user message is only its text; an assistant message also records how it came to be (citations,
/// intent, model, template version, tokens) so a conversation can be understood and audited later.
/// </summary>
public sealed class ChatMessage
{
    public const int MaxIntentLength = 50;
    public const int MaxModelLength = 100;
    public const int MaxTemplateVersionLength = 100;

    private ChatMessage()
    {
    }

    public Guid Id { get; private set; }

    public Guid ChatId { get; private set; }

    public ChatRole Role { get; private set; }

    public string Content { get; private set; } = string.Empty;

    /// <summary>The cited chunks as a JSON array (<c>[{n, documentId, fileName, page}]</c>); null when nothing was cited.</summary>
    public string? CitationsJson { get; private set; }

    public string? Intent { get; private set; }

    public string? Model { get; private set; }

    public string? TemplateVersion { get; private set; }

    public int? TokensIn { get; private set; }

    public int? TokensOut { get; private set; }

    /// <summary>The fallback model (Ollama) answered instead of the main one (spec 5.1 step 13).</summary>
    public bool FallbackUsed { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static ChatMessage FromUser(Guid chatId, string content, DateTimeOffset now) =>
        new() { Id = Guid.NewGuid(), ChatId = chatId, Role = ChatRole.User, Content = content, CreatedAt = now };

    public static ChatMessage FromAssistant(
        Guid chatId,
        string content,
        string? citationsJson,
        string? intent,
        string? model,
        string? templateVersion,
        int? tokensIn,
        int? tokensOut,
        bool fallbackUsed,
        DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            Role = ChatRole.Assistant,
            Content = content,
            CitationsJson = citationsJson,
            Intent = Truncate(intent, MaxIntentLength),
            Model = Truncate(model, MaxModelLength),
            TemplateVersion = Truncate(templateVersion, MaxTemplateVersionLength),
            TokensIn = tokensIn,
            TokensOut = tokensOut,
            FallbackUsed = fallbackUsed,
            CreatedAt = now,
        };

    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
