using DocuMind.Application;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.UnitTests.Pipeline;
using DocuMind.Application.UnitTests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Abstractions;

public class HandlerRegistrationTests
{
    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(TestCurrentUser.Anonymous());
        services.AddSingleton<CallLog>(); // dependency of the sample handlers in Pipeline/, which share this assembly
        services.AddHandlersFromAssembly(typeof(HandlerRegistrationTests).Assembly);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void Command_handler_with_a_result_value_is_resolved_by_its_interface()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<CreateThing, Guid>>();

        handler.ShouldNotBeNull();
        handler.GetType().Name.ShouldStartWith("GuardedCommandHandler");
    }

    [Fact]
    public void Command_handler_without_a_result_value_is_resolved_by_its_interface()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<DeleteThing>>();

        handler.ShouldNotBeNull();
        handler.GetType().Name.ShouldStartWith("GuardedCommandHandler");
    }

    [Fact]
    public void Query_handler_is_resolved_by_its_interface()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<IQueryHandler<GetThing, string>>();

        handler.ShouldNotBeNull();
        handler.GetType().Name.ShouldStartWith("GuardedQueryHandler");
    }

    [Fact]
    public void Abstract_handler_classes_are_not_registered()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetService<ICommandHandler<UnhandledCommand, string>>();

        handler.ShouldBeNull();
    }

    [Fact]
    public async Task Resolved_handler_can_be_executed()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IQueryHandler<GetThing, string>>();

        var result = await handler.Handle(new GetThing(Guid.NewGuid()), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe("thing");
    }

    [Fact]
    public void Add_application_registers_handlers_without_throwing()
    {
        var services = new ServiceCollection();

        Should.NotThrow(() => services.AddApplication());
    }

    [Fact]
    public void The_concrete_handler_class_is_not_a_service_so_nothing_can_inject_it_around_the_guard()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetService<CreateThingHandler>().ShouldBeNull();
        scope.ServiceProvider.GetService<GetThingHandler>().ShouldBeNull();
    }
}
