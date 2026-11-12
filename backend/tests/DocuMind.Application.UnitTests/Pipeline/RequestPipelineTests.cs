using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Pipeline;

// --- sample requests, handlers and validators used only by these tests --------------------------------------------------

public sealed class CallLog
{
    public List<string> Calls { get; } = [];
}

public sealed record OpenCommand(string Text);

public sealed class OpenCommandHandler(CallLog log) : ICommandHandler<OpenCommand, string>
{
    public Task<Result<string>> Handle(OpenCommand command, CancellationToken cancellationToken)
    {
        log.Calls.Add(nameof(OpenCommand));
        return Task.FromResult(Result.Success(command.Text));
    }
}

[RequiresAuthentication]
public sealed record SignedInQuery;

public sealed class SignedInQueryHandler(CallLog log) : IQueryHandler<SignedInQuery, string>
{
    public Task<Result<string>> Handle(SignedInQuery query, CancellationToken cancellationToken)
    {
        log.Calls.Add(nameof(SignedInQuery));
        return Task.FromResult(Result.Success("ok"));
    }
}

[RequiresRole(Role.Admin)]
public sealed record AdminCommand(int Amount);

public sealed class AdminCommandHandler(CallLog log) : ICommandHandler<AdminCommand>
{
    public Task<Result> Handle(AdminCommand command, CancellationToken cancellationToken)
    {
        log.Calls.Add(nameof(AdminCommand));
        return Task.FromResult(Result.Success());
    }
}

public sealed class AdminCommandValidator : AbstractValidator<AdminCommand>
{
    public AdminCommandValidator()
    {
        RuleFor(c => c.Amount).GreaterThan(0).WithMessage("Amount must be positive.");
        RuleFor(c => c.Amount).LessThan(100).WithMessage("Amount must be below 100.");
    }
}

[RequiresRole(Role.Manager, Role.Admin)]
public sealed record StaffQuery;

public sealed class StaffQueryHandler(CallLog log) : IQueryHandler<StaffQuery, string>
{
    public Task<Result<string>> Handle(StaffQuery query, CancellationToken cancellationToken)
    {
        log.Calls.Add(nameof(StaffQuery));
        return Task.FromResult(Result.Success("staff"));
    }
}

[RequiresRole]
public sealed record MisconfiguredQuery;

public sealed class MisconfiguredQueryHandler(CallLog log) : IQueryHandler<MisconfiguredQuery, string>
{
    public Task<Result<string>> Handle(MisconfiguredQuery query, CancellationToken cancellationToken)
    {
        log.Calls.Add(nameof(MisconfiguredQuery));
        return Task.FromResult(Result.Success("never"));
    }
}

/// <summary>Acceptance criterion A10 (validators) and the defence-in-depth part of A4/A14: the pipeline around every handler.</summary>
public class RequestPipelineTests
{
    private readonly CallLog _log = new();
    private readonly TestCurrentUser _user = TestCurrentUser.Anonymous();

    private ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_log);
        services.AddSingleton<ICurrentUser>(_user);
        services.AddHandlersFromAssembly(typeof(RequestPipelineTests).Assembly);
        return services.BuildServiceProvider();
    }

    private async Task<Result> RunCommand<TCommand>(TCommand command)
    {
        using var provider = Provider();
        return await provider.GetRequiredService<ICommandHandler<TCommand>>().Handle(command, CancellationToken.None);
    }

    private async Task<Result<string>> RunQuery<TQuery>(TQuery query)
    {
        using var provider = Provider();
        return await provider.GetRequiredService<IQueryHandler<TQuery, string>>().Handle(query, CancellationToken.None);
    }

    [Fact]
    public async Task A_request_without_requirements_is_open_to_anonymous_callers()
    {
        using var provider = Provider();

        var result = await provider.GetRequiredService<ICommandHandler<OpenCommand, string>>()
            .Handle(new OpenCommand("hello"), CancellationToken.None);

        result.Value.ShouldBe("hello");
    }

    [Fact]
    public async Task An_anonymous_caller_is_unauthorized_for_a_signed_in_request_and_the_handler_never_runs()
    {
        var result = await RunQuery(new SignedInQuery());

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
        _log.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Any_signed_in_role_may_run_a_signed_in_request()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Viewer;

        var result = await RunQuery(new SignedInQuery());

        result.IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Manager)]
    public async Task A_role_that_is_not_listed_is_forbidden_and_the_handler_never_runs(Role role)
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = role;

        var result = await RunCommand(new AdminCommand(5));

        result.Error.Type.ShouldBe(ErrorType.Forbidden);
        _log.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_anonymous_caller_is_unauthorized_not_forbidden_for_an_admin_request()
    {
        var result = await RunCommand(new AdminCommand(5));

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task A_listed_role_runs_the_handler()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Admin;

        var result = await RunCommand(new AdminCommand(5));

        result.IsSuccess.ShouldBeTrue();
        _log.Calls.ShouldBe([nameof(AdminCommand)]);
    }

    [Theory]
    [InlineData(Role.Manager, true)]
    [InlineData(Role.Admin, true)]
    [InlineData(Role.Viewer, false)]
    public async Task Several_roles_can_be_listed(Role role, bool allowed)
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = role;

        var result = await RunQuery(new StaffQuery());

        result.IsSuccess.ShouldBe(allowed);
    }

    [Fact]
    public async Task An_empty_role_list_matches_nobody_so_a_mistake_fails_closed()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Admin;

        var result = await RunQuery(new MisconfiguredQuery());

        result.Error.Type.ShouldBe(ErrorType.Forbidden);
    }

    [Fact]
    public async Task A_caller_with_a_user_id_but_no_role_is_treated_as_not_signed_in()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = null;

        var result = await RunQuery(new SignedInQuery());

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task Invalid_input_returns_field_level_validation_errors_and_the_handler_never_runs()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Admin;

        var result = await RunCommand(new AdminCommand(-1));

        result.Error.Type.ShouldBe(ErrorType.Validation);
        result.Error.FieldErrors.ShouldNotBeNull().ShouldContainKey(nameof(AdminCommand.Amount));
        result.Error.FieldErrors[nameof(AdminCommand.Amount)].ShouldBe(["Amount must be positive."]);
        _log.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Authorization_is_checked_before_validation_so_outsiders_learn_nothing_about_the_input_rules()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Viewer;

        var result = await RunCommand(new AdminCommand(-1));

        result.Error.Type.ShouldBe(ErrorType.Forbidden);
        result.Error.FieldErrors.ShouldBeNull();
    }

    [Fact]
    public async Task Messages_from_several_rules_on_one_field_are_all_reported()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Admin;

        var tooSmall = await RunCommand(new AdminCommand(0));
        var tooBig = await RunCommand(new AdminCommand(500));

        tooSmall.Error.FieldErrors!["Amount"].ShouldBe(["Amount must be positive."]);
        tooBig.Error.FieldErrors!["Amount"].ShouldBe(["Amount must be below 100."]);
    }
}
