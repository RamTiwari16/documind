using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Application.Audit;
using DocuMind.Application.Folders;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using FluentValidation;

namespace DocuMind.Application.UnitTests.Pipeline;

/// <summary>
/// Structural tests over the REAL Application assembly. They fail when someone adds a use case and forgets to say who
/// may run it or to validate its input: the cheapest place to stop an authorization gap.
/// </summary>
public class ApplicationSurfaceTests
{
    private static readonly Type[] AnonymousByDesign = [typeof(LoginCommand), typeof(RefreshCommand), typeof(LogoutCommand)];

    private static readonly Type[] WithoutInput = [typeof(GetCurrentUserQuery), typeof(ListMyFoldersQuery)];

    private static readonly Type[] AdminOnly =
    [
        typeof(ListUsersQuery),
        typeof(CreateUserCommand),
        typeof(ChangeUserRoleCommand),
        typeof(CreateFolderCommand),
        typeof(GetFolderPermissionsQuery),
        typeof(SetFolderPermissionsCommand),
        typeof(ListAuditLogsQuery),
    ];

    private static readonly System.Reflection.Assembly ApplicationAssembly = typeof(DependencyInjection).Assembly;

    private static List<Type> RequestTypes() =>
        ApplicationAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false })
            .SelectMany(t => t.GetInterfaces())
            .Where(i => i.IsGenericType &&
                        (i.GetGenericTypeDefinition() == typeof(ICommandHandler<>) ||
                         i.GetGenericTypeDefinition() == typeof(ICommandHandler<,>) ||
                         i.GetGenericTypeDefinition() == typeof(IQueryHandler<,>)))
            .Select(i => i.GetGenericArguments()[0])
            .Distinct()
            .ToList();

    [Fact]
    public void The_surface_test_actually_finds_the_use_cases()
    {
        RequestTypes().Count.ShouldBeGreaterThanOrEqualTo(13);
    }

    [Fact]
    public void Every_request_says_who_may_run_it_unless_it_is_on_the_anonymous_list()
    {
        var undeclared = RequestTypes()
            .Where(t => !AnonymousByDesign.Contains(t))
            .Where(t => t.GetCustomAttributes(typeof(RequiresRoleAttribute), false).Length == 0 &&
                        t.GetCustomAttributes(typeof(RequiresAuthenticationAttribute), false).Length == 0)
            .Select(t => t.Name);

        undeclared.ShouldBeEmpty();
    }

    [Fact]
    public void The_anonymous_list_is_exactly_login_refresh_and_logout()
    {
        var anonymous = RequestTypes()
            .Where(t => t.GetCustomAttributes(typeof(RequiresRoleAttribute), false).Length == 0 &&
                        t.GetCustomAttributes(typeof(RequiresAuthenticationAttribute), false).Length == 0);

        anonymous.ShouldBe(AnonymousByDesign, ignoreOrder: true);
    }

    [Fact]
    public void Exactly_the_expected_requests_are_admin_only()
    {
        var adminOnly = RequestTypes()
            .Where(t => t.GetCustomAttributes(typeof(RequiresRoleAttribute), false)
                .Cast<RequiresRoleAttribute>()
                .Any(a => a.Roles.Count == 1 && a.Roles.Contains(Role.Admin)));

        adminOnly.ShouldBe(AdminOnly, ignoreOrder: true);
    }

    [Fact]
    public void Every_request_that_takes_input_has_a_validator()
    {
        var validated = ApplicationAssembly.GetTypes()
            .SelectMany(t => t.GetInterfaces())
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IValidator<>))
            .Select(i => i.GetGenericArguments()[0])
            .ToHashSet();

        var unvalidated = RequestTypes()
            .Where(t => !WithoutInput.Contains(t))
            .Where(t => !validated.Contains(t))
            .Select(t => t.Name);

        unvalidated.ShouldBeEmpty();
    }
}
