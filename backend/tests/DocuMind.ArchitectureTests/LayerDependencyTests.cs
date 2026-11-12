using System.Reflection;
using DocuMind.Domain.Common;
using NetArchTest.Rules;
using ApplicationAssemblyMarker = DocuMind.Application.DependencyInjection;
using InfrastructureAssemblyMarker = DocuMind.Infrastructure.DependencyInjection;

namespace DocuMind.ArchitectureTests;

public class LayerDependencyTests
{
    private static readonly Assembly DomainAssembly = typeof(Result).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ApplicationAssemblyMarker).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(InfrastructureAssemblyMarker).Assembly;
    private static readonly Assembly ApiAssembly = typeof(Program).Assembly;

    private const string Domain = "DocuMind.Domain";
    private const string Application = "DocuMind.Application";
    private const string Infrastructure = "DocuMind.Infrastructure";
    private const string Api = "DocuMind.Api";

    [Fact]
    public void Every_layer_contains_types_so_the_rules_are_not_vacuous()
    {
        Types.InAssembly(DomainAssembly).GetTypes().ShouldNotBeEmpty();
        Types.InAssembly(ApplicationAssembly).GetTypes().ShouldNotBeEmpty();
        Types.InAssembly(InfrastructureAssembly).GetTypes().ShouldNotBeEmpty();
    }

    [Fact]
    public void Domain_does_not_depend_on_any_other_layer()
    {
        var result = Types.InAssembly(DomainAssembly)
            .ShouldNot().HaveDependencyOnAny(Application, Infrastructure, Api)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FailureMessage(result));
    }

    [Fact]
    public void Domain_references_only_the_base_class_library()
    {
        ReferencedAssemblyNames(DomainAssembly).ShouldAllBe(name => IsBaseClassLibrary(name));
    }

    [Fact]
    public void Application_depends_only_on_Domain_the_DI_abstractions_EF_Core_and_FluentValidation()
    {
        // IAppDbContext exposes DbSet<T> (spec 4.2), so the provider-neutral EF Core package is allowed. A SQL Server
        // provider, ASP.NET Core or ASP.NET Core Identity here would break the layering and is rejected.
        var allowed = new[]
        {
            "DocuMind.Domain",
            "Microsoft.Extensions.DependencyInjection.Abstractions",
            "Microsoft.EntityFrameworkCore",
            "FluentValidation",
        };

        var offenders = ReferencedAssemblyNames(ApplicationAssembly)
            .Where(name => !IsBaseClassLibrary(name) && !allowed.Contains(name))
            .ToArray();

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void Application_does_not_depend_on_Infrastructure_or_Api()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .ShouldNot().HaveDependencyOnAny(Infrastructure, Api)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FailureMessage(result));
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_Api()
    {
        var result = Types.InAssembly(InfrastructureAssembly)
            .ShouldNot().HaveDependencyOnAny(Api)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FailureMessage(result));
    }

    [Theory]
    [InlineData(Domain)]
    [InlineData(Application)]
    [InlineData(Infrastructure)]
    [InlineData(Api)]
    public void Modules_do_not_reach_into_each_other(string layerNamespace)
    {
        var assembly = layerNamespace switch
        {
            Domain => DomainAssembly,
            Application => ApplicationAssembly,
            Infrastructure => InfrastructureAssembly,
            _ => ApiAssembly,
        };

        var violations = ModuleBoundaries.FindViolations(
            assembly, layerNamespace, ModuleBoundaries.LayerRoots, ModuleBoundaries.Modules);

        violations.ShouldBeEmpty();
    }

    private static IEnumerable<string> ReferencedAssemblyNames(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty);

    private static bool IsBaseClassLibrary(string name) =>
        name.StartsWith("System", StringComparison.Ordinal) || name == "netstandard";

    private static string FailureMessage(TestResult result) =>
        "Offending types: " + string.Join(", ", result.FailingTypeNames ?? []);
}
