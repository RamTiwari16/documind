using System.Reflection;
using DocuMind.Domain.Common;
using NetArchTest.Rules;
using ApplicationAssemblyMarker = DocuMind.Application.DependencyInjection;
using InfrastructureAssemblyMarker = DocuMind.Infrastructure.DependencyInjection;

namespace DocuMind.ArchitectureTests;

/// <summary>
/// The Memories module (M5, acceptance criterion N7): it exists in every layer, reaches the other modules only through their
/// <c>Contracts</c> namespaces, and is reached by them (the chat) only through <c>DocuMind.Application.Contracts.Memories</c>.
/// The generic boundary theory in <see cref="LayerDependencyTests"/> covers the module once it is in the module list (it is) but would
/// pass vacuously for a namespace that does not exist; these tests make sure it does.
/// </summary>
public class MemoriesModuleTests
{
    private static readonly Assembly DomainAssembly = typeof(Result).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ApplicationAssemblyMarker).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(InfrastructureAssemblyMarker).Assembly;
    private static readonly Assembly ApiAssembly = typeof(Program).Assembly;

    private static readonly string[] OtherModules = ["Identity", "Folders", "Documents", "Chats", "Audit"];

    private static Assembly AssemblyOf(string layer) => layer switch
    {
        "DocuMind.Domain" => DomainAssembly,
        "DocuMind.Application" => ApplicationAssembly,
        "DocuMind.Infrastructure" => InfrastructureAssembly,
        _ => ApiAssembly,
    };

    [Theory]
    [InlineData("DocuMind.Domain")]
    [InlineData("DocuMind.Application")]
    [InlineData("DocuMind.Infrastructure")]
    [InlineData("DocuMind.Api")]
    public void The_memories_module_has_types_in_every_layer_so_the_boundary_rules_are_not_vacuous(string layer)
    {
        Types.InAssembly(AssemblyOf(layer)).That().ResideInNamespace($"{layer}.Memories").GetTypes().ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("DocuMind.Domain")]
    [InlineData("DocuMind.Application")]
    [InlineData("DocuMind.Infrastructure")]
    [InlineData("DocuMind.Api")]
    public void Memories_reaches_other_modules_only_through_their_Contracts(string layer)
    {
        var foreign = ModuleBoundaries.LayerRoots.SelectMany(root => OtherModules.Select(module => $"{root}.{module}")).ToArray();

        var result = Types.InAssembly(AssemblyOf(layer))
            .That().ResideInNamespace($"{layer}.Memories")
            .ShouldNot().HaveDependencyOnAny(foreign)
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void No_other_module_reaches_into_Memories_the_chat_uses_the_contract()
    {
        var memoriesNamespaces = ModuleBoundaries.LayerRoots.Select(layer => $"{layer}.Memories").ToArray();

        foreach (var (assembly, root) in new[]
        {
            (DomainAssembly, "DocuMind.Domain"), (ApplicationAssembly, "DocuMind.Application"),
            (InfrastructureAssembly, "DocuMind.Infrastructure"), (ApiAssembly, "DocuMind.Api"),
        })
        {
            foreach (var module in OtherModules)
            {
                var result = Types.InAssembly(assembly)
                    .That().ResideInNamespace($"{root}.{module}")
                    .ShouldNot().HaveDependencyOnAny(memoriesNamespaces)
                    .GetResult();

                (result.FailingTypeNames ?? []).ShouldBeEmpty($"{root}.{module} must not use the Memories module");
            }
        }
    }

    [Fact]
    public void The_memories_contract_lives_in_the_contracts_namespace_as_an_interface()
    {
        var contract = Types.InAssembly(ApplicationAssembly).That().ResideInNamespace("DocuMind.Application.Contracts.Memories").GetTypes().ToList();

        contract.ShouldContain(type => type.Name == "IUserMemories" && type.IsInterface);
    }

    [Fact]
    public void The_memories_contract_does_not_depend_on_the_chat_or_on_the_memories_module_itself()
    {
        // A contract is a neutral meeting point: the module that offers it depends on it, not the other way round.
        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace("DocuMind.Application.Contracts.Memories")
            .ShouldNot().HaveDependencyOnAny("DocuMind.Application.Chats", "DocuMind.Application.Memories")
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void The_chat_depends_on_memories_through_the_contract_only()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace("DocuMind.Application.Chats")
            .ShouldNot().HaveDependencyOnAny("DocuMind.Application.Memories", "DocuMind.Domain.Memories")
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void The_module_list_of_the_boundary_rules_includes_the_memories_module()
    {
        ModuleBoundaries.Modules.ShouldContain("Memories");
    }
}
