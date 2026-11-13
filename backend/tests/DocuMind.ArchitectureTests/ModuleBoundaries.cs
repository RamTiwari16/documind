using System.Reflection;
using System.Text.RegularExpressions;
using NetArchTest.Rules;

namespace DocuMind.ArchitectureTests;

/// <summary>
/// Modules (Identity, Folders, ...) own a sub-namespace in every layer: <c>DocuMind.{Layer}.{Module}</c>.
/// Code in one module may use its own module in other layers, but never another module's namespace in ANY layer.
/// Modules talk to each other only through <c>DocuMind.{Layer}.Contracts.{Module}</c>.
/// </summary>
internal static class ModuleBoundaries
{
    public static readonly string[] Modules = ["Identity", "Folders", "Documents", "Chats", "Memory", "Audit"];

    public static readonly string[] LayerRoots =
        ["DocuMind.Domain", "DocuMind.Application", "DocuMind.Infrastructure", "DocuMind.Api"];

    public static IReadOnlyList<string> FindViolations(
        Assembly assembly,
        string ownRoot,
        IReadOnlyCollection<string> layerRoots,
        IReadOnlyCollection<string> modules)
    {
        var violations = new List<string>();

        foreach (var module in modules)
        {
            var foreignModules = layerRoots
                .SelectMany(root => modules.Where(other => other != module).Select(other => $"{root}.{other}"))
                .ToArray();
            if (foreignModules.Length == 0)
            {
                continue;
            }

            var result = Types.InAssembly(assembly)
                .That().ResideInNamespaceMatching($"""^{Regex.Escape(ownRoot)}\.{Regex.Escape(module)}(\.|$)""")
                .ShouldNot().HaveDependencyOnAny(foreignModules)
                .GetResult();

            violations.AddRange(result.FailingTypeNames ?? []);
        }

        return violations;
    }
}
