using System.Reflection;
using System.Text.RegularExpressions;
using NetArchTest.Rules;

namespace DocuMind.ArchitectureTests;

/// <summary>
/// Modules (Identity, Folders, ...) own a sub-namespace per layer and may only talk to each other through
/// <c>{root}.Contracts.{Module}</c>. Anything else is a boundary violation.
/// </summary>
internal static class ModuleBoundaries
{
    public static readonly string[] Modules = ["Identity", "Folders", "Documents", "Chat", "Memory", "Audit"];

    public static IReadOnlyList<string> FindViolations(Assembly assembly, string rootNamespace, IReadOnlyCollection<string> modules)
    {
        var violations = new List<string>();

        foreach (var module in modules)
        {
            var foreignModules = modules.Where(other => other != module).Select(other => $"{rootNamespace}.{other}").ToArray();
            if (foreignModules.Length == 0)
            {
                continue;
            }

            var result = Types.InAssembly(assembly)
                .That().ResideInNamespaceMatching($"""^{Regex.Escape(rootNamespace)}\.{Regex.Escape(module)}(\.|$)""")
                .ShouldNot().HaveDependencyOnAny(foreignModules)
                .GetResult();

            violations.AddRange(result.FailingTypeNames ?? []);
        }

        return violations;
    }
}
