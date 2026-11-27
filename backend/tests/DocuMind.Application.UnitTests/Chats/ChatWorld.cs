using DocuMind.Application.Abstractions;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Contracts.Memories;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Application.Memories;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Memories;
using Microsoft.Extensions.DependencyInjection;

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
/// as substitutes (and the real memories service over the same lists), and the real handlers on top of them. The handlers are built
/// from a service provider that holds these parts, so the tests do not depend on the order of a constructor's parameters.
/// </summary>
internal sealed class ChatWorld
{
    public const string FolderAName = "Public Circulars";
    public const string FolderBName = "Internal Policies";

    private readonly Role _role;

    public ChatWorld(Role role = Role.Viewer)
    {
        _role = role;
        CurrentUser = TestCurrentUser.As(role, UserId);
        Users.GetContextAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new UserContext(UserId, "Asha Rao", "Compliance", "en"));
        CanRead((FolderA, FolderAName));
        ContextTokens.Issue(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => new ContextToken($"ctx-{call.ArgAt<Guid>(0):N}-{call.ArgAt<Guid>(1):N}", Clock.UtcNow.AddSeconds(120)));
        Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().ToDictionary(id => id, _ => FolderA));
        Documents.GetNotReadyIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Guid>());

        var services = new ServiceCollection();
        services.AddSingleton(Db.Context);
        services.AddSingleton<IClock>(Clock);
        Memories = ActivatorUtilities.CreateInstance<UserMemories>(services.BuildServiceProvider());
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

    /// <summary>The context-token service (M6): the real one lives in Infrastructure; here it hands out a recognisable value per user and chat.</summary>
    public IContextTokens ContextTokens { get; } = Substitute.For<IContextTokens>();

    /// <summary>The real memories service over the same lists as <see cref="Db"/>.</summary>
    public UserMemories Memories { get; }

    public ScriptedAiClient Ai { get; } = new();

    /// <summary>Makes the caller able to read exactly these folders, through BOTH ways the Folders contract answers (ids, and ids with names).</summary>
    public void CanRead(params (Guid Id, string Name)[] folders)
    {
        var ids = folders.Select(f => f.Id).ToList();
        var named = folders.Select(f => new ReadableFolder(f.Id, f.Name)).ToList();
        Folders.GetReadableFolderIdsAsync(UserId, _role, Arg.Any<CancellationToken>()).Returns(ids);
        Folders.GetReadableFoldersAsync(UserId, _role, Arg.Any<CancellationToken>()).Returns(named);
    }

    /// <summary>Like <see cref="CanRead"/>, for a long list of ids whose names do not matter ("Folder 0", "Folder 1", ...).</summary>
    public void CanReadIds(IReadOnlyList<Guid> ids) => CanRead(ids.Select((id, index) => (id, $"Folder {index}")).ToArray());

    private ServiceProvider Provider(string? correlationId = "corr-7")
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(CurrentUser);
        services.AddSingleton(Db.Context);
        services.AddSingleton(Folders);
        services.AddSingleton(Users);
        services.AddSingleton<IClock>(Clock);
        services.AddSingleton<ICorrelationContext>(new FixedCorrelation(correlationId));
        services.AddSingleton<IUserMemories>(Memories);
        services.AddSingleton<IAuditTrail>(Audit);
        services.AddSingleton(Documents);
        services.AddSingleton(ContextTokens);
        services.AddSingleton<IAiChatClient>(Ai);
        return services.BuildServiceProvider();
    }

    public StartChatTurnCommandHandler Start(string? correlationId = "corr-7") =>
        ActivatorUtilities.CreateInstance<StartChatTurnCommandHandler>(Provider(correlationId));

    public CompleteChatTurnCommandHandler Complete() => ActivatorUtilities.CreateInstance<CompleteChatTurnCommandHandler>(Provider());

    /// <summary>How many chats one user may keep in this world (the production default is 500).</summary>
    public int MaxChatsPerUser { get; set; } = 500;

    public CreateChatCommandHandler Create() => new(CurrentUser, Db.Context, Clock, new FixedChatSettings(MaxChatsPerUser));

    public ChatStreamProcessor Processor() => ActivatorUtilities.CreateInstance<ChatStreamProcessor>(Provider(), Complete());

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

    /// <summary>Lays out <paramref name="count"/> alternating user and assistant messages ("message 0", "message 1", ...), oldest first.</summary>
    public List<ChatMessage> AddConversation(Chat chat, int count) =>
        Enumerable.Range(0, count)
            .Select(i => AddMessage(chat, i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}", secondsAgo: 1000 - i))
            .ToList();

    /// <summary>Stores a memory directly (no limit, no duplicate check), <paramref name="minutesAgo"/> minutes before "now".</summary>
    public UserMemory AddMemory(string text, Guid? owner = null, int minutesAgo = 0)
    {
        var memory = MemorySeed.Make(owner ?? UserId, text, Clock.UtcNow.AddMinutes(-minutesAgo));
        Db.UserMemories.Add(memory);
        return memory;
    }

    /// <summary>A turn as StartChatTurn would hand it over, for the processor tests.</summary>
    public ChatTurn Turn(Chat? chat = null, string language = "en", IReadOnlyList<Guid>? allowedFolders = null)
    {
        chat ??= AddChat();
        return new ChatTurn(chat.Id, Clock.UtcNow, RequestFor(chat, language, allowedFolders, new AiChatHistory(null, [])), AllowedFoldersTruncated: false);
    }

    /// <summary>
    /// A turn whose chat already holds <paramref name="messageCount"/> messages in the database and whose request carries exactly those
    /// messages as history, as StartChatTurn would have built it for a chat without a summary.
    /// </summary>
    public (Chat Chat, ChatTurn Turn) TurnWithHistory(int messageCount)
    {
        var chat = AddChat();
        var messages = AddConversation(chat, messageCount);
        var history = new AiChatHistory(
            null, messages.Select(m => new AiChatHistoryMessage(m.Role == ChatRole.User ? "user" : "assistant", m.Content)).ToList());
        return (chat, new ChatTurn(chat.Id, Clock.UtcNow, RequestFor(chat, "en", null, history), AllowedFoldersTruncated: false));
    }

    private AiChatRequest RequestFor(Chat chat, string language, IReadOnlyList<Guid>? allowedFolders, AiChatHistory history) =>
        new(
            ChatId: chat.Id,
            CorrelationId: "corr-7",
            Question: "What is the notice period?",
            User: new AiChatUser(UserId, "Asha Rao", "Viewer", "Compliance", language),
            AllowedFolderIds: allowedFolders ?? [FolderA],
            Folders: [],
            AllowedTools: [],
            Memories: [],
            History: history,
            ContextToken: null);

    public static AiCitation Cite(Guid documentId, int n = 1, string fileName = "Leave policy.pdf", int page = 3) => new(n, documentId, fileName, page);
}
