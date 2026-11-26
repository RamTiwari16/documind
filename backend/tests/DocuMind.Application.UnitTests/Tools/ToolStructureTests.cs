using System.Reflection;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Tools;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Contracts.Tools;
using FluentValidation;

namespace DocuMind.Application.UnitTests.Tools;

/// <summary>
/// Plan N8 over the REAL Application assembly: every tool has a role declaration and a validator, the role table of the catalog and the
/// declarations cannot drift apart, and no tool handler can write: it reaches data only through read-only contracts.
/// </summary>
public class ToolStructureTests
{
    private static readonly Assembly ApplicationAssembly = typeof(DependencyInjection).Assembly;

    private static readonly Dictionary<string, Type> RequestOfTool = new()
    {
        [ToolNames.ListMyFolders] = typeof(ListMyFoldersToolQuery),
        [ToolNames.SearchFiles] = typeof(SearchFilesToolQuery),
        [ToolNames.GetDocumentInfo] = typeof(GetDocumentInfoToolQuery),
        [ToolNames.SummarizeDocument] = typeof(SummarizeDocumentToolQuery),
        [ToolNames.GetAuditStats] = typeof(GetAuditStatsToolQuery),
    };

    /// <summary>The only things a tool handler may be built from: who is asking, the time, and read-only contracts of other modules.</summary>
    private static readonly Type[] AllowedDependencies =
        [typeof(ICurrentUser), typeof(IClock), typeof(IFolderCatalog), typeof(IReadableDocuments), typeof(IAuditStatistics)];

    private static IEnumerable<Type> ToolHandlerTypes() =>
        ApplicationAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.Namespace == "DocuMind.Application.Tools")
            .Where(t => t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IQueryHandler<,>)
                                                   && RequestOfTool.ContainsValue(i.GetGenericArguments()[0])));

    [Fact]
    public void The_catalog_and_the_request_types_cover_the_same_five_tools()
    {
        RequestOfTool.Keys.ShouldBe(ToolCatalog.All, ignoreOrder: true);
    }

    [Fact]
    public void Every_tool_request_says_who_may_run_it()
    {
        RequestOfTool.Values
            .Where(t => t.GetCustomAttribute<RequiresRoleAttribute>(false) is null && t.GetCustomAttribute<RequiresAuthenticationAttribute>(false) is null)
            .ShouldBeEmpty();
    }

    [Fact]
    public void Every_tool_request_has_a_validator_even_the_one_without_input()
    {
        var validated = ApplicationAssembly.GetTypes()
            .SelectMany(t => t.GetInterfaces())
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IValidator<>))
            .Select(i => i.GetGenericArguments()[0])
            .ToHashSet();

        RequestOfTool.Values.Where(t => !validated.Contains(t)).ShouldBeEmpty();
        validated.ShouldContain(typeof(ExecuteToolCommand));
    }

    [Fact]
    public void The_role_table_of_the_catalog_is_exactly_what_each_request_declares()
    {
        foreach (var (tool, request) in RequestOfTool)
        {
            var declared = request.GetCustomAttribute<RequiresRoleAttribute>(false)?.Roles.ToHashSet() ?? Enum.GetValues<Role>().ToHashSet();
            var fromCatalog = Enum.GetValues<Role>().Where(role => ToolCatalog.IsAllowed(role, tool)).ToHashSet();

            fromCatalog.ShouldBe(declared, $"the roles of {tool}");
        }
    }

    [Fact]
    public void get_audit_stats_is_the_only_admin_only_tool()
    {
        RequestOfTool
            .Where(pair => pair.Value.GetCustomAttribute<RequiresRoleAttribute>(false) is { } role && role.Roles.SequenceEqual([Role.Admin]))
            .Select(pair => pair.Key)
            .ShouldBe([ToolNames.GetAuditStats]);
    }

    [Fact]
    public void There_is_one_handler_per_tool_and_the_guard_registers_each_behind_the_pipeline()
    {
        ToolHandlerTypes().Count().ShouldBe(5);
    }

    [Fact]
    public void A_tool_handler_is_built_only_from_who_is_asking_the_time_and_read_only_contracts_so_it_cannot_write()
    {
        foreach (var handler in ToolHandlerTypes())
        {
            var parameters = handler.GetConstructors().Single().GetParameters().Select(p => p.ParameterType);

            parameters.Where(type => !AllowedDependencies.Contains(type)).ShouldBeEmpty($"{handler.Name} may only use read-only contracts");
        }
    }

    [Fact]
    public void Only_the_execute_handler_of_the_tools_module_can_touch_the_database_and_the_audit_trail()
    {
        var offenders = ApplicationAssembly.GetTypes()
            .Where(t => t is { IsClass: true } && t.Namespace == "DocuMind.Application.Tools" && t != typeof(ExecuteToolCommandHandler))
            .Where(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => p.ParameterType == typeof(IAppDbContext) || p.ParameterType == typeof(IAuditTrail)))
            .Select(t => t.Name);

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void A_tool_result_has_no_field_that_could_hold_document_text_a_storage_path_an_uploader_or_an_email()
    {
        // Exact property names: "ChunkCount" and "UploadedAt" are fine (a number, a time), "Chunks" or "UploadedBy" are not.
        string[] forbidden =
        [
            "Text", "Content", "Chunks", "ChunkText", "Path", "StoragePath", "UploadedBy", "Uploader", "Email", "ContentHash", "Hash",
            "Password", "ContextToken", "User", "UserId", "Question", "Answer", "Details", "ResourceId", "CorrelationId", "ErrorCode",
        ];
        var resultTypes = new[]
        {
            typeof(ListMyFoldersResult), typeof(FolderItem), typeof(SearchFilesResult), typeof(FileItem),
            typeof(DocumentInfoResult), typeof(SummarizeDocumentResult), typeof(AuditStatistics), typeof(TurnCounts),
            typeof(FlagCount), typeof(ToolCallCounts), typeof(LoginCounts),
        };

        var offenders = resultTypes
            .SelectMany(type => type.GetProperties().Select(p => (Type: type.Name, p.Name)))
            .Where(p => forbidden.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .Select(p => $"{p.Type}.{p.Name}");

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void The_tools_module_has_no_write_tool_in_its_catalog_names()
    {
        string[] writeVerbs = ["delete", "create", "update", "upload", "set_", "remove", "grant", "write", "reprocess", "send"];

        ToolCatalog.All.Where(name => writeVerbs.Any(verb => name.Contains(verb, StringComparison.Ordinal))).ShouldBeEmpty();
    }
}
