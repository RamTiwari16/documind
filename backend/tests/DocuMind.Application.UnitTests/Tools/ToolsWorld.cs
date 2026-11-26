using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Tools;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Tools;

internal sealed class FixedToolSettings(int maxCalls = 5, TimeSpan? timeout = null) : IToolSettings
{
    public string InternalApiKey { get; } = "test-internal-key";

    public int MaxCallsPerToken { get; } = maxCalls;

    public TimeSpan ToolTimeout { get; } = timeout ?? TimeSpan.FromSeconds(10);
}

/// <summary>
/// The common set-up of the tool tests: a signed-in caller with a role (what the tool endpoint's authentication handler builds from the
/// DATABASE), the contracts the tools read through as substitutes, the real limiter, and the real handlers behind the real guard
/// (<c>AddApplication</c>), so a test goes through the same pipeline as production.
/// </summary>
internal sealed class ToolsWorld
{
    public ToolsWorld(Role role = Role.Viewer, int maxCalls = 5, TimeSpan? timeout = null)
    {
        Role = role;
        CurrentUser = TestCurrentUser.As(role, UserId);
        Settings = new FixedToolSettings(maxCalls, timeout);
        Limiter = new InMemoryToolCallLimiter(Settings, Clock);
        Folders.ListReadableAsync(UserId, role, Arg.Any<CancellationToken>()).Returns([new AccessibleFolder(FolderA, "Public Circulars", true)]);
    }

    public Role Role { get; }

    public FakeDb Db { get; } = new();

    public FakeClock Clock { get; } = FakeClock.At2026();

    public RecordingAuditTrail Audit { get; } = new();

    public Guid UserId { get; } = Guid.NewGuid();

    public Guid ChatId { get; } = Guid.NewGuid();

    public Guid FolderA { get; } = Guid.NewGuid();

    public TestCurrentUser CurrentUser { get; }

    public FixedToolSettings Settings { get; }

    public InMemoryToolCallLimiter Limiter { get; }

    public IFolderCatalog Folders { get; } = Substitute.For<IFolderCatalog>();

    public IReadableDocuments Documents { get; } = Substitute.For<IReadableDocuments>();

    public IAuditStatistics AuditStats { get; } = Substitute.For<IAuditStatistics>();

    public string TokenId { get; set; } = "token-1";

    public DateTimeOffset TokenExpiresAt => Clock.UtcNow.AddSeconds(120);

    private ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(CurrentUser);
        services.AddSingleton(Db.Context);
        services.AddSingleton<IClock>(Clock);
        services.AddSingleton<ICorrelationContext>(new FixedCorrelation("corr-9"));
        services.AddSingleton<DocuMind.Application.Contracts.Audit.IAuditTrail>(Audit);
        services.AddSingleton<IToolSettings>(Settings);
        services.AddSingleton<IToolCallLimiter>(Limiter);
        services.AddSingleton(Folders);
        services.AddSingleton(Documents);
        services.AddSingleton(AuditStats);
        // The chat turn is part of AddApplication and needs its own ports to be built; the tool tests never resolve it.
        services.AddApplication();
        return services.BuildServiceProvider();
    }

    /// <summary>The use case as the endpoint calls it: behind the guard.</summary>
    public ICommandHandler<ExecuteToolCommand, ToolResponse> Executor() =>
        Provider().GetRequiredService<ICommandHandler<ExecuteToolCommand, ToolResponse>>();

    public T Handler<T>()
        where T : notnull => Provider().GetRequiredService<T>();

    public ExecuteToolCommand Command(string tool, string? argumentsJson = null) =>
        new(tool, argumentsJson is null ? null : JsonDocument.Parse(argumentsJson).RootElement.Clone(), ChatId, TokenId, TokenExpiresAt);

    public Task<Result<ToolResponse>> RunAsync(string tool, string? argumentsJson = null, CancellationToken cancellationToken = default) =>
        Executor().Handle(Command(tool, argumentsJson), cancellationToken);

    public static ReadableDocument Document(
        Guid? id = null, string fileName = "Leave policy.pdf", Guid? folderId = null, string folderName = "Public Circulars", string status = "Ready") =>
        new(id ?? Guid.NewGuid(), fileName, folderId ?? Guid.NewGuid(), folderName, status, status == "Ready", 2048, 6, new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));
}
