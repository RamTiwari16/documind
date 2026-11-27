using System.Reflection;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NetArchTest.Rules;
using ApplicationAssemblyMarker = DocuMind.Application.DependencyInjection;
using InfrastructureAssemblyMarker = DocuMind.Infrastructure.DependencyInjection;

namespace DocuMind.ArchitectureTests;

/// <summary>
/// The Tools module (M6, acceptance criterion N8): it exists in every layer, reaches the other modules only through their
/// <c>Contracts</c> namespaces (so a tool cannot reach a table, only the read-only contracts), is reached by the chat only through
/// <c>DocuMind.Application.Contracts.Tools</c>, and its HTTP door is the one route that is NOT public: not in the OpenAPI file's
/// source (ignored by the API explorer), authenticated by its own scheme only, and not proxied by nginx.
/// </summary>
public class ToolsModuleTests
{
    private static readonly Assembly DomainAssembly = typeof(Result).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(ApplicationAssemblyMarker).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(InfrastructureAssemblyMarker).Assembly;
    private static readonly Assembly ApiAssembly = typeof(Program).Assembly;

    private static readonly string[] OtherModules = ["Identity", "Folders", "Documents", "Chats", "Memory", "Memories", "Audit"];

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
    public void The_tools_module_has_types_in_every_layer_so_the_boundary_rules_are_not_vacuous(string layer)
    {
        Types.InAssembly(AssemblyOf(layer)).That().ResideInNamespace($"{layer}.Tools").GetTypes().ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("DocuMind.Domain")]
    [InlineData("DocuMind.Application")]
    [InlineData("DocuMind.Infrastructure")]
    [InlineData("DocuMind.Api")]
    public void Tools_reaches_other_modules_only_through_their_Contracts(string layer)
    {
        var foreign = ModuleBoundaries.LayerRoots.SelectMany(root => OtherModules.Select(module => $"{root}.{module}")).ToArray();

        var result = Types.InAssembly(AssemblyOf(layer))
            .That().ResideInNamespace($"{layer}.Tools")
            .ShouldNot().HaveDependencyOnAny(foreign)
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void No_other_module_reaches_into_Tools_the_chat_and_the_api_door_use_the_contract_and_the_catalog()
    {
        var toolsNamespaces = ModuleBoundaries.LayerRoots.Select(layer => $"{layer}.Tools").ToArray();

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
                    .ShouldNot().HaveDependencyOnAny(toolsNamespaces)
                    .GetResult();

                (result.FailingTypeNames ?? []).ShouldBeEmpty($"{root}.{module} must not use the Tools module");
            }
        }
    }

    [Fact]
    public void The_tools_contract_lives_in_the_contracts_namespace_as_an_interface()
    {
        var contract = Types.InAssembly(ApplicationAssembly).That().ResideInNamespace("DocuMind.Application.Contracts.Tools").GetTypes().ToList();

        contract.ShouldContain(type => type.Name == "IContextTokens" && type.IsInterface);
    }

    [Fact]
    public void The_chat_depends_on_tools_through_the_contract_and_the_catalog_only()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace("DocuMind.Application.Chats")
            .ShouldNot().HaveDependencyOnAny("DocuMind.Application.Tools", "DocuMind.Domain.Tools")
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void The_module_list_of_the_boundary_rules_includes_the_tools_module()
    {
        ModuleBoundaries.Modules.ShouldContain("Tools");
    }

    [Fact]
    public void The_tools_application_code_does_no_file_or_network_io_it_only_calls_read_only_contracts()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace("DocuMind.Application.Tools")
            .ShouldNot().HaveDependencyOnAny("System.IO", "System.Net.Http", "System.Diagnostics.Process")
            .GetResult();

        (result.FailingTypeNames ?? []).ShouldBeEmpty();
    }

    [Fact]
    public void Tool_handlers_live_only_in_the_application_layer_where_the_guard_registers_them()
    {
        var outside = new[] { DomainAssembly, InfrastructureAssembly, ApiAssembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.Namespace?.Contains(".Tools", StringComparison.Ordinal) == true && type is { IsClass: true, IsAbstract: false })
            .Where(type => type.GetInterfaces().Any(i => i.IsGenericType
                && (i.GetGenericTypeDefinition() == typeof(IQueryHandler<,>) || i.GetGenericTypeDefinition() == typeof(ICommandHandler<,>))));

        outside.ShouldBeEmpty();
    }

    // --- the door --------------------------------------------------------------------------------------------------------------------

    private static readonly Type[] ToolControllers = ApiAssembly.GetTypes()
        .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract && type.Namespace == "DocuMind.Api.Tools")
        .ToArray();

    [Fact]
    public void There_is_exactly_one_tool_controller_so_the_door_rules_below_are_not_vacuous()
    {
        ToolControllers.Length.ShouldBe(1);
    }

    [Fact]
    public void The_tool_controller_is_hidden_from_the_api_explorer_so_it_can_never_enter_the_public_openapi_file()
    {
        var hidden = ToolControllers.Single().GetCustomAttribute<ApiExplorerSettingsAttribute>();

        hidden.ShouldNotBeNull();
        hidden.IgnoreApi.ShouldBeTrue();
    }

    [Fact]
    public void The_tool_controller_routes_under_internal_tools_and_nowhere_else()
    {
        ToolControllers.Single().GetCustomAttribute<RouteAttribute>()!.Template.ShouldBe("internal/tools");
        ApiAssembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && type.Namespace != "DocuMind.Api.Tools")
            .Select(type => type.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty)
            .Where(template => template.StartsWith("internal", StringComparison.OrdinalIgnoreCase))
            .ShouldBeEmpty();
    }

    [Fact]
    public void The_tool_controller_asks_for_its_own_authentication_scheme_only_and_is_never_anonymous()
    {
        var authorize = ToolControllers.Single().GetCustomAttributes<AuthorizeAttribute>().ToList();

        authorize.ShouldHaveSingleItem().AuthenticationSchemes.ShouldBe("ToolContext");
        ToolControllers.Single().GetCustomAttribute<AllowAnonymousAttribute>().ShouldBeNull();
        ToolControllers.Single().GetMethods().Where(m => m.GetCustomAttribute<AllowAnonymousAttribute>() is not null).ShouldBeEmpty();
    }

    [Fact]
    public void No_other_controller_accepts_the_tool_scheme_and_the_tool_controller_does_not_accept_the_bearer_scheme()
    {
        ApiAssembly.GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && type.Namespace != "DocuMind.Api.Tools")
            .SelectMany(type => type.GetCustomAttributes<AuthorizeAttribute>().Select(a => (type.Name, a.AuthenticationSchemes)))
            .Where(item => item.AuthenticationSchemes?.Contains("ToolContext", StringComparison.Ordinal) == true)
            .ShouldBeEmpty();

        ToolControllers.Single().GetCustomAttributes<AuthorizeAttribute>()
            .Select(a => a.AuthenticationSchemes ?? string.Empty)
            .ShouldAllBe(schemes => !schemes.Contains("Bearer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_tool_controller_declares_its_four_kilobyte_body_limit()
    {
        var action = ToolControllers.Single().GetMethods().Single(m => m.GetCustomAttributes<HttpPostAttribute>().Any());

        var limit = action.GetCustomAttributes().OfType<Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata>().SingleOrDefault();

        limit.ShouldNotBeNull();
        limit.MaxRequestBodySize.ShouldBe(4096);
    }

    // --- nginx -------------------------------------------------------------------------------------------------------------------------

    private static string RepoFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "docker-compose.yml")))
            {
                return Path.Combine([directory.FullName, .. parts]);
            }
        }

        throw new InvalidOperationException("docker-compose.yml was not found above the test binaries.");
    }

    [Fact]
    public void The_nginx_config_has_no_internal_route_and_proxies_nothing_but_api_paths()
    {
        var conf = File.ReadAllText(RepoFile("frontend", "nginx.conf"));

        conf.ShouldNotContain("/internal");
        // Each block runs from one "location" keyword to the next; its first line is the pattern.
        var blocks = Regex.Split(conf, @"(?m)^\s*location\s+").Skip(1).ToList();
        blocks.Count.ShouldBeGreaterThan(0);

        foreach (var block in blocks.Where(b => b.Contains("proxy_pass", StringComparison.Ordinal)))
        {
            block.Split('\n')[0].ShouldContain("/api", customMessage: $"a proxied location must be an /api path: {block.Split('\n')[0]}");
        }
    }

    [Fact]
    public void The_nginx_config_still_sends_everything_else_to_the_single_page_app_not_to_the_api()
    {
        var conf = File.ReadAllText(RepoFile("frontend", "nginx.conf"));

        Regex.Matches(conf, @"proxy_pass\s+(?<target>[^;]+);").Select(m => m.Groups["target"].Value).Distinct().ShouldBe(["http://api:8080"]);
        conf.ShouldContain("try_files $uri $uri/ /index.html");
    }
}
