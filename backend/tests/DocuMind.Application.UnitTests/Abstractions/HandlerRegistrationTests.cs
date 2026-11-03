using DocuMind.Application;
using DocuMind.Application.Abstractions.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Abstractions;

public class HandlerRegistrationTests
{
    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddHandlersFromAssembly(typeof(HandlerRegistrationTests).Assembly);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void Command_handler_with_a_result_value_is_resolved_by_its_interface()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<CreateThing, Guid>>();

        handler.ShouldBeOfType<CreateThingHandler>();
    }

    [Fact]
    public void Command_handler_without_a_result_value_is_resolved_by_its_interface()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<DeleteThing>>();

        handler.ShouldBeOfType<DeleteThingHandler>();
    }

    [Fact]
    public void Query_handler_is_resolved_by_its_interface()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<IQueryHandler<GetThing, string>>();

        handler.ShouldBeOfType<GetThingHandler>();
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
}
