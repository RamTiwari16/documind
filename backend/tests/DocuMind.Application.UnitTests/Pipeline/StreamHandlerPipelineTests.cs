using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Pipeline;

// --- sample stream requests, handlers and validators used only by these tests ---------------------------------------------

[RequiresAuthentication]
public sealed record SampleStreamRequest(string Text);

public sealed class SampleStreamRequestValidator : AbstractValidator<SampleStreamRequest>
{
    public SampleStreamRequestValidator() => RuleFor(r => r.Text).NotEmpty();
}

public sealed class SampleStreamHandler(CallLog log) : IStreamHandler<SampleStreamRequest, string>
{
    public Task<Result<IAsyncEnumerable<string>>> Handle(SampleStreamRequest request, CancellationToken cancellationToken)
    {
        log.Calls.Add(nameof(SampleStreamRequest));
        return Task.FromResult(Result.Success(Words(request.Text)));
    }

    private static async IAsyncEnumerable<string> Words(string text)
    {
        foreach (var word in text.Split(' '))
        {
            yield return word;
        }

        await Task.CompletedTask;
    }
}

/// <summary>
/// ADR-006 / ADR-010 / acceptance criterion C17: the streaming path goes through the SAME guard as every other handler:
/// authentication first, then validation, and the handler never runs for a caller who fails either.
/// </summary>
public class StreamHandlerPipelineTests
{
    private readonly CallLog _log = new();
    private readonly TestCurrentUser _user = TestCurrentUser.Anonymous();

    private ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_log);
        services.AddSingleton<ICurrentUser>(_user);
        services.AddHandlersFromAssembly(typeof(StreamHandlerPipelineTests).Assembly);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private async Task<Result<IAsyncEnumerable<string>>> Run(SampleStreamRequest request)
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStreamHandler<SampleStreamRequest, string>>().Handle(request, CancellationToken.None);
    }

    [Fact]
    public void A_stream_handler_is_resolved_only_behind_the_guard()
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<IStreamHandler<SampleStreamRequest, string>>();

        handler.GetType().Name.ShouldStartWith("GuardedStreamHandler");
    }

    [Fact]
    public void The_concrete_stream_handler_is_not_a_service_so_nothing_can_inject_it_around_the_guard()
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetService<SampleStreamHandler>().ShouldBeNull();
    }

    [Fact]
    public async Task An_anonymous_caller_is_unauthorized_and_the_stream_handler_never_runs()
    {
        var result = await Run(new SampleStreamRequest("hello"));

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
        _log.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Authorization_is_checked_before_validation_so_an_anonymous_caller_learns_nothing_about_the_input_rules()
    {
        var result = await Run(new SampleStreamRequest(string.Empty));

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
        _log.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_signed_in_caller_with_invalid_input_gets_a_validation_failure_and_the_stream_handler_never_runs()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Viewer;

        var result = await Run(new SampleStreamRequest(string.Empty));

        result.Error.Type.ShouldBe(ErrorType.Validation);
        result.Error.Code.ShouldBe("Validation.Failed");
        result.Error.FieldErrors!.Keys.ShouldContain("Text");
        _log.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_signed_in_caller_with_valid_input_gets_the_events()
    {
        _user.UserId = Guid.NewGuid();
        _user.Role = Role.Viewer;

        var result = await Run(new SampleStreamRequest("one two three"));

        var words = new List<string>();
        await foreach (var word in result.Value)
        {
            words.Add(word);
        }

        words.ShouldBe(["one", "two", "three"]);
        _log.Calls.ShouldBe([nameof(SampleStreamRequest)]);
    }

    [Fact]
    public void A_new_handler_shape_cannot_appear_without_somebody_deciding_how_it_is_guarded()
    {
        // Every handler interface of the messaging namespace is wrapped by a guard in DependencyInjection.Guards. A new one
        // (a fifth shape) fails here until it has its guard AND a test like those above.
        var shapes = typeof(IStreamHandler<,>).Assembly.GetTypes()
            .Where(type => type is { IsInterface: true, IsGenericTypeDefinition: true } && type.Namespace == typeof(IStreamHandler<,>).Namespace)
            .Select(type => type.Name)
            .Order()
            .ToArray();

        shapes.ShouldBe(["ICommandHandler`1", "ICommandHandler`2", "IQueryHandler`2", "IStreamHandler`2"]);
    }
}
