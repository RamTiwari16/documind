using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Contracts.Memories;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Application.Memories;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// <c>AddApplication()</c> is the whole composition of the Application layer: with the ports (the database, the AI client, the
/// contracts of the other modules, the clock) registered, nothing else is needed to resolve the chat turn. In particular the stream
/// processor, which lives here, is registered here and not by the host.
/// </summary>
public class ChatCompositionTests
{
    private static ServiceProvider ProviderWithOnlyThePorts()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton(Substitute.For<IAppDbContext>());
        services.AddSingleton(Substitute.For<IClock>());
        services.AddSingleton(Substitute.For<ICorrelationContext>());
        services.AddSingleton(Substitute.For<IAuditTrail>());
        services.AddSingleton(Substitute.For<IReadableFolders>());
        services.AddSingleton(Substitute.For<IUserDirectory>());
        services.AddSingleton(Substitute.For<IDocumentCatalog>());
        services.AddSingleton(Substitute.For<IUserMemories>());
        services.AddSingleton(Substitute.For<IContextTokens>());
        services.AddSingleton(Substitute.For<IChatSettings>());
        services.AddSingleton(Substitute.For<IAiChatClient>());
        services.AddApplication(); // and nothing else: no host registers the processor
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_chat_turn_resolves_from_AddApplication_and_the_ports_alone_behind_the_guard()
    {
        using var provider = ProviderWithOnlyThePorts();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<IStreamHandler<SendChatMessageRequest, AiChatEvent>>();

        handler.GetType().Name.ShouldStartWith("GuardedStreamHandler");
    }

    [Fact]
    public void The_memory_use_cases_resolve_from_AddApplication_and_the_ports_alone_behind_the_guard()
    {
        using var provider = ProviderWithOnlyThePorts();
        using var scope = provider.CreateScope();

        var list = scope.ServiceProvider.GetRequiredService<IQueryHandler<ListMyMemoriesQuery, IReadOnlyList<MemoryItem>>>();
        var delete = scope.ServiceProvider.GetRequiredService<ICommandHandler<DeleteMyMemoryCommand>>();

        list.GetType().Name.ShouldStartWith("GuardedQueryHandler");
        delete.GetType().Name.ShouldStartWith("GuardedCommandHandler");
    }

    [Fact]
    public void The_stream_processor_is_a_scoped_service_of_the_application_layer()
    {
        using var provider = ProviderWithOnlyThePorts();
        using var scope = provider.CreateScope();

        var first = scope.ServiceProvider.GetRequiredService<ChatStreamProcessor>();
        var second = scope.ServiceProvider.GetRequiredService<ChatStreamProcessor>();

        first.ShouldBeSameAs(second);
        using var other = provider.CreateScope();
        other.ServiceProvider.GetRequiredService<ChatStreamProcessor>().ShouldNotBeSameAs(first);
    }
}
