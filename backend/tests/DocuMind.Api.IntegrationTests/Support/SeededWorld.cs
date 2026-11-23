using DocuMind.Application.Folders;
using DocuMind.Application.Identity;

namespace DocuMind.Api.IntegrationTests.Support;

public sealed record Session(string Token, UserProfile User, string RefreshCookie);

/// <summary>
/// The demo data every database starts with: three signed-in users and the two demo folders.
/// "Public Circulars": Manager Write, Viewer Read. "Internal Policies": Manager Read, Viewer none.
/// </summary>
public sealed class SeededWorld
{
    public required ApiClient Client { get; init; }

    public required Session Admin { get; init; }

    public required Session Manager { get; init; }

    public required Session Viewer { get; init; }

    public required Guid CircularsId { get; init; }

    public required Guid PoliciesId { get; init; }

    /// <summary>Documents set up by tests that need them (the access matrix); empty until a test fills it.</summary>
    public DocumentPool Docs { get; } = new();

    /// <summary>Chats set up by tests that need them (the access matrix), per caller; empty until a test fills it.</summary>
    public ChatPool Chats { get; } = new();

    /// <summary>Memories set up by tests that need them (the access matrix), per caller; empty until a test fills it.</summary>
    public MemoryPool Memories { get; } = new();

    public static async Task<SeededWorld> LoadAsync(ApiFactory factory)
    {
        var client = factory.NewClient();
        var admin = await SignIn(client, ApiFactory.AdminEmail, factory.AdminPassword);
        var manager = await SignIn(client, ApiFactory.ManagerEmail, factory.ManagerPassword);
        var viewer = await SignIn(client, ApiFactory.ViewerEmail, factory.ViewerPassword);

        var folders = await ApiClient.ReadAsync<List<FolderSummary>>(await client.GetAsync("/api/folders", admin.Token));

        return new SeededWorld
        {
            Client = client,
            Admin = admin,
            Manager = manager,
            Viewer = viewer,
            CircularsId = folders.Single(f => f.Name == "Public Circulars").Id,
            PoliciesId = folders.Single(f => f.Name == "Internal Policies").Id,
        };
    }

    public static async Task<Session> SignIn(ApiClient client, string email, string password)
    {
        var login = await client.LoginAsync(email, password);
        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK, $"login of {email} failed");
        return new Session(login.AccessToken, login.Body!.User, login.RefreshCookie!);
    }

    public string TokenFor(string caller) => caller switch
    {
        "anonymous" => string.Empty,
        "viewer" => Viewer.Token,
        "manager" => Manager.Token,
        "admin" => Admin.Token,
        _ => throw new ArgumentOutOfRangeException(nameof(caller)),
    };
}

/// <summary>Chats per caller ("viewer", "manager", "admin") and name. "Take" hands out a different one each time, for requests that use a chat up (delete).</summary>
public sealed class ChatPool
{
    private readonly Dictionary<(string Caller, string Name), Queue<Guid>> _queues = [];

    public void Add(string caller, string name, Guid chatId)
    {
        if (!_queues.TryGetValue((caller, name), out var queue))
        {
            _queues[(caller, name)] = queue = new Queue<Guid>();
        }

        queue.Enqueue(chatId);
    }

    /// <summary>The first chat of that caller with that name, left in place.</summary>
    public Guid Peek(string caller, string name) => _queues[(caller, name)].Peek();

    /// <summary>The next unused chat of that caller with that name.</summary>
    public Guid Take(string caller, string name) => _queues[(caller, name)].Dequeue();
}

/// <summary>Memory ids per caller ("viewer", "manager", "admin") and name. "Take" hands out a different one each time, for requests that use a memory up (delete).</summary>
public sealed class MemoryPool
{
    private readonly Dictionary<(string Caller, string Name), Queue<Guid>> _queues = [];

    public void Add(string caller, string name, Guid memoryId)
    {
        if (!_queues.TryGetValue((caller, name), out var queue))
        {
            _queues[(caller, name)] = queue = new Queue<Guid>();
        }

        queue.Enqueue(memoryId);
    }

    /// <summary>The first memory of that caller with that name, left in place.</summary>
    public Guid Peek(string caller, string name) => _queues[(caller, name)].Peek();

    /// <summary>The next unused memory of that caller with that name.</summary>
    public Guid Take(string caller, string name) => _queues[(caller, name)].Dequeue();
}

/// <summary>Named documents. "Take" hands out a different one each time, for requests that use a document up (delete, reprocess).</summary>
public sealed class DocumentPool
{
    private readonly Dictionary<string, Queue<Guid>> _queues = [];

    public void Add(string name, Guid documentId)
    {
        if (!_queues.TryGetValue(name, out var queue))
        {
            _queues[name] = queue = new Queue<Guid>();
        }

        queue.Enqueue(documentId);
    }

    /// <summary>The first document with that name, left in place (read-only requests use it over and over).</summary>
    public Guid Peek(string name) => _queues[name].Peek();

    /// <summary>The next unused document with that name.</summary>
    public Guid Take(string name) => _queues[name].Dequeue();
}
