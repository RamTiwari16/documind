using DocuMind.Application.Chats;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Chats;

public sealed class ChatOptions
{
    public const string SectionName = "Chats";

    /// <summary>The most chats one user may keep. Reaching it makes <c>POST /api/chats</c> answer 409; nothing is deleted automatically.</summary>
    public int MaxPerUser { get; set; } = 500;
}

internal sealed class ChatOptionsValidator : IValidateOptions<ChatOptions>
{
    public ValidateOptionsResult Validate(string? name, ChatOptions options) =>
        options.MaxPerUser < 1
            ? ValidateOptionsResult.Fail("Chats:MaxPerUser must be at least 1.")
            : ValidateOptionsResult.Success;
}

internal sealed class ChatSettings(IOptions<ChatOptions> options) : IChatSettings
{
    public int MaxChatsPerUser => options.Value.MaxPerUser;
}
