using DocuMind.Application.Abstractions;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>The AI service, scripted. Records what it was sent.</summary>
internal sealed class ScriptedAiClient : IAiChatClient
{
    public List<AiChatRequest> Requests { get; } = [];

    public Func<AiChatRequest, CancellationToken, IAsyncEnumerable<AiChatEvent>> Script { get; set; } = (_, _) => Stream();

    public IAsyncEnumerable<AiChatEvent> StreamAsync(AiChatRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Script(request, cancellationToken);
    }

    public static async IAsyncEnumerable<AiChatEvent> Stream(params AiChatEvent[] events)
    {
        foreach (var chatEvent in events)
        {
            yield return chatEvent;
        }

        await Task.CompletedTask;
    }

    /// <summary>The events, then a failure of the stream (a cut connection, a timeout, a malformed event...).</summary>
    public static async IAsyncEnumerable<AiChatEvent> StreamThenFail(Exception failure, params AiChatEvent[] events)
    {
        foreach (var chatEvent in events)
        {
            yield return chatEvent;
        }

        await Task.CompletedTask;
        throw failure;
    }

    public static AiMetaEvent Meta() => new("document_question", "fake-model", "system.v1");

    public static AiDoneEvent Done(params string[] flags) =>
        new() { TokensIn = 100, TokensOut = 10, FallbackUsed = false, GuardrailFlags = flags };
}

internal sealed class FixedChatSettings(int maxChatsPerUser) : IChatSettings
{
    public int MaxChatsPerUser { get; } = maxChatsPerUser;
}

/// <summary>
/// The common set-up of the chat tests: lists for a database, a signed-in user with a role, the contracts of the other modules
/// as substitutes, and the real handlers on top of them.
/// </summary>
internal sealed class ChatWorld
{
    public ChatWorld(Role role = Role.Viewer)
    {
        CurrentUser = TestCurrentUser.As(role, UserId);
        Users.GetContextAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new UserContext(UserId, "Asha Rao", "Compliance", "en"));
        Folders.GetReadableFolderIdsAsync(UserId, role, Arg.Any<CancellationToken>()).Returns([FolderA]);
        Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().ToDictionary(id => id, _ => FolderA));
        Documents.GetNotReadyIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Guid>());
    }

    public FakeDb Db { get; } = new();

    public FakeClock Clock { get; } = FakeClock.At2026();

    public RecordingAuditTrail Audit { get; } = new();

    public Guid UserId { get; } = Guid.NewGuid();

    public Guid FolderA { get; } = Guid.NewGuid();

    public Guid FolderB { get; } = Guid.NewGuid();

    public TestCurrentUser CurrentUser { get; }

    public IReadableFolders Folders { get; } = Substitute.For<IReadableFolders>();

    public IUserDirectory Users { get; } = Substitute.For<IUserDirectory>();

    public IDocumentCatalog Documents { get; } = Substitute.For<IDocumentCatalog>();

    public ScriptedAiClient Ai { get; } = new();

    public StartChatTurnCommandHandler Start(string? correlationId = "corr-7") =>
        new(CurrentUser, Db.Context, Folders, Users, Clock, new FixedCorrelation(correlationId));

    public CompleteChatTurnCommandHandler Complete() => new(CurrentUser, Db.Context, Audit, Clock);

    /// <summary>How many chats one user may keep in this world (the production default is 500).</summary>
    public int MaxChatsPerUser { get; set; } = 500;

    public CreateChatCommandHandler Create() => new(CurrentUser, Db.Context, Clock, new FixedChatSettings(MaxChatsPerUser));

    public ChatStreamProcessor Processor() => new(Ai, Documents, Complete());

    public Chat AddChat(Guid? owner = null, string? title = null)
    {
        var chat = Chat.Create(owner ?? UserId, title, Clock.UtcNow);
        Db.Chats.Add(chat);
        return chat;
    }

    /// <summary>Adds a message <paramref name="secondsAgo"/> seconds before "now" (so tests can lay out a conversation in order).</summary>
    public ChatMessage AddMessage(Chat chat, ChatRole role, string text, int secondsAgo)
    {
        var at = Clock.UtcNow.AddSeconds(-secondsAgo);
        var message = role == ChatRole.User
            ? ChatMessage.FromUser(chat.Id, text, at)
            : ChatMessage.FromAssistant(chat.Id, text, null, "document_question", "fake-model", "system.v1", 10, 5, false, at);
        Db.ChatMessages.Add(message);
        return message;
    }

    /// <summary>A turn as StartChatTurn would hand it over, for the processor tests.</summary>
    public ChatTurn Turn(Chat? chat = null, string language = "en", IReadOnlyList<Guid>? allowedFolders = null)
    {
        chat ??= AddChat();
        var request = new AiChatRequest(
            chat.Id,
            "corr-7",
            "What is the notice period?",
            new AiChatUser(UserId, "Asha Rao", "Viewer", "Compliance", language),
            allowedFolders ?? [FolderA],
            [],
            [],
            new AiChatHistory(null, []),
            null);
        return new ChatTurn(chat.Id, Clock.UtcNow, request, AllowedFoldersTruncated: false);
    }

    public static AiCitation Cite(Guid documentId, int n = 1, string fileName = "Leave policy.pdf", int page = 3) => new(n, documentId, fileName, page);
}
