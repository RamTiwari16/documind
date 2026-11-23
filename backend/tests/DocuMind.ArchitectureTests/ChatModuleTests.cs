using System.Reflection;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Domain.Common;
using NetArchTest.Rules;
using ApplicationAssemblyMarker = DocuMind.Application.DependencyInjection;
using InfrastructureAssemblyMarker = DocuMind.Infrastructure.DependencyInjection;

namespace DocuMind.ArchitectureTests;

/// <summary>
/// The Chat module (ADR-010): it exists in every layer, reaches the other modules only through their <c>Contracts</c>
/// namespaces, and the streaming use case is guarded like every other one. The generic boundary theory in
/// <see cref="LayerDependencyTests"/> would pass vacuously for a module whose namespace does not exist; these tests make sure it does.
/// </summary>
public class ChatModuleTests
{
    private static readonly Assembly DomainAssembly = typeof(Result).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ApplicationAssemblyMarker).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(InfrastructureAssemblyMarker).Assembly;
    private static readonly Assembly ApiAssembly = typeof(Program).Assembly;

    private static readonly string[] OtherModuleRoots = ["Identity", "Folders", "Documents", "Memory", "Memories", "Audit"];

    [Theory]
    [InlineData("DocuMind.Domain")]
    [InlineData("DocuMind.Application")]
    [InlineData("DocuMind.Infrastructure")]
    [InlineData("DocuMind.Api")]
    public void The_chat_module_has_types_in_every_layer_so_the_boundary_rules_are_not_vacuous(string layer)
    {
        var assembly = layer switch
        {
            "DocuMind.Domain" => DomainAssembly,
            "DocuMind.Application" => ApplicationAssembly,
            "DocuMind.Infrastructure" => InfrastructureAssembly,
            _ => ApiAssembly,
        };

        Types.InAssembly(assembly).That().ResideInNamespace($"{layer}.Chats").GetTypes().ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("DocuMind.Domain")]
    [InlineData("DocuMind.Application")]
    [InlineData("DocuMind.Infrastructure")]
    [InlineData("DocuMind.Api")]
    public void Chat_reaches_other_modules_only_through_their_Contracts(string layer)
    {
        var assembly = layer switch
        {
            "DocuMind.Domain" => DomainAssembly,
            "DocuMind.Application" => ApplicationAssembly,
            "DocuMind.Infrastructure" => InfrastructureAssembly,
            _ => ApiAssembly,
        };
        var foreign = ModuleBoundaries.LayerRoots.SelectMany(root => OtherModuleRoots.Select(module => $"{root}.{module}")).ToArray();

        var result = Types.InAssembly(assembly)
            .That().ResideInNamespace($"{layer}.Chats")
            .ShouldNot().HaveDependencyOnAny(foreign)
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void No_other_module_reaches_into_Chat()
    {
        foreach (var (assembly, root) in new[]
        {
            (DomainAssembly, "DocuMind.Domain"), (ApplicationAssembly, "DocuMind.Application"),
            (InfrastructureAssembly, "DocuMind.Infrastructure"), (ApiAssembly, "DocuMind.Api"),
        })
        {
            var chatNamespaces = ModuleBoundaries.LayerRoots.Select(layer => $"{layer}.Chats").ToArray();
            foreach (var module in OtherModuleRoots)
            {
                var result = Types.InAssembly(assembly)
                    .That().ResideInNamespace($"{root}.{module}")
                    .ShouldNot().HaveDependencyOnAny(chatNamespaces)
                    .GetResult();

                (result.FailingTypeNames ?? []).ShouldBeEmpty($"{root}.{module} must not use the Chat module");
            }
        }
    }

    [Fact]
    public void Chat_does_not_use_Identity_internals_the_user_context_comes_through_the_directory_contract()
    {
        Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace("DocuMind.Application.Chats")
            .ShouldNot().HaveDependencyOn("DocuMind.Application.Identity")
            .GetResult().IsSuccessful.ShouldBeTrue();
    }

    private static IEnumerable<Type> StreamHandlersIn(params Assembly[] assemblies) =>
        assemblies.SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .Where(type => type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStreamHandler<,>)));

    [Fact]
    public void Stream_handlers_live_only_in_the_application_layer_where_the_guard_registers_them()
    {
        // Their requests are checked for [RequiresAuthentication] and a validator by the structural tests of the Application project.
        // Here: nothing outside Application implements the shape, which would sit outside the guard's registration.
        StreamHandlersIn(ApplicationAssembly).ShouldNotBeEmpty();
        StreamHandlersIn(DomainAssembly, InfrastructureAssembly, ApiAssembly).ShouldBeEmpty();
    }
}
