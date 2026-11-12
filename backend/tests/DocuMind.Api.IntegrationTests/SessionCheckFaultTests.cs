using System.Net.Http.Headers;
using DocuMind.Application.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// The real API with a session check the test controls. What the check does is set per test through <see cref="Check"/>: wait for
/// the client to go away, throw a database fault, throw a cancellation. Everything else (JWT validation, the pipeline, the
/// exception handlers, the log) is the real thing.
/// </summary>
public sealed class ScriptedSessionApiFactory : ApiFactory
{
    public CollectingSink Sink { get; } = new();

    /// <summary>What the session check does for the next requests; by default the session is valid.</summary>
    public Func<CancellationToken, Task<bool>> Check { get; set; } = _ => Task.FromResult(true);

    protected override void ConfigureExtraServices(IServiceCollection services)
    {
        services.AddSingleton<ILogEventSink>(Sink);
        services.RemoveAll<ISessionValidator>();
        services.AddScoped<ISessionValidator>(_ => new ScriptedSessionValidator(this));
    }

    private sealed class ScriptedSessionValidator(ScriptedSessionApiFactory factory) : ISessionValidator
    {
        public Task<bool> IsCurrentAsync(Guid userId, string securityStamp, CancellationToken cancellationToken) => factory.Check(cancellationToken);
    }
}

/// <summary>
/// The JwtBearer event that checks the session catches a cancellation (so a client that goes away does not make the framework
/// log an Error), and nothing else. These tests pin what it must NOT do: hide a real database fault as a quiet 401, hide a
/// cancellation that did not come from the client, or let an aborted request through as signed in.
/// </summary>
public class SessionCheckFaultTests(ScriptedSessionApiFactory factory) : IClassFixture<ScriptedSessionApiFactory>
{
    /// <summary>A real-looking SQL Server fault that is not a cancellation (error 208, "Invalid object name").</summary>
    private static SqlException DatabaseFault() => SqlExceptionFactory.Create((208, 16));

    private async Task<string> SignInAsync(ApiClient client)
    {
        factory.Check = _ => Task.FromResult(true); // the sign-in itself never runs the check, but keep the default explicit
        return await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
    }

    private List<string> ErrorsSince(int from) => factory.Sink.Events.Skip(from).Where(e => e.Level >= LogEventLevel.Error)
        .Select(e => $"{e.Level}: {e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)} | {e.Exception?.GetType().Name}")
        .ToList();

    private async Task<string?> WaitForStatusOfAsync(int from, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var found = factory.Sink.Events.Skip(from).FirstOrDefault(e =>
                e.Properties.TryGetValue("RequestPath", out var p) && p.ToString().Contains(path, StringComparison.Ordinal)
                && e.Properties.ContainsKey("StatusCode"));
            if (found is not null)
            {
                return found.Properties["StatusCode"].ToString();
            }

            await Task.Delay(25);
        }

        return null;
    }

    [SqlServerFact]
    public async Task A_database_fault_during_the_session_check_is_a_500_with_an_error_never_a_quiet_401()
    {
        var client = factory.NewClient();
        var token = await SignInAsync(client);
        factory.Check = _ => throw DatabaseFault();
        var from = factory.Sink.Events.Count;

        var response = await client.GetAsync("/api/me", token);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError, "an outage must not look like 'you are not signed in'");
        ErrorsSince(from).ShouldNotBeEmpty("a real database fault must be logged at Error");
    }

    [SqlServerFact]
    public async Task A_database_fault_that_arrives_after_the_client_has_gone_is_still_a_500()
    {
        // The client gives up while the check is running, and then the check fails with a REAL fault (not a cancellation). Only
        // a cancellation may be turned into a quiet 401; the fault must stay what it is.
        var client = factory.NewClient();
        var token = await SignInAsync(client);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawAbort = false;
        factory.Check = async requestAborted =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), requestAborted);
            }
            catch (OperationCanceledException)
            {
                // the client has gone: now fail with a real fault, as a database that breaks just then would
            }

            sawAbort = requestAborted.IsCancellationRequested;
            throw DatabaseFault();
        };

        var from = factory.Sink.Events.Count;
        using var abort = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var call = client.Http.SendAsync(request, abort.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await abort.CancelAsync();
        try
        {
            using var ignored = await call.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // the client gave up, as intended
        }

        var status = await WaitForStatusOfAsync(from, "/api/me");

        sawAbort.ShouldBeTrue("the fault must have been raised AFTER the client had gone");
        status.ShouldBe("500", "a real fault is not hidden because the client happened to leave");
        ErrorsSince(from).ShouldNotBeEmpty();
    }

    [SqlServerFact]
    public async Task A_cancellation_that_did_not_come_from_the_client_is_not_hidden_as_a_401()
    {
        // The client is still there, yet the check was cancelled by something else. Nobody gave up, so this is a fault.
        var client = factory.NewClient();
        var token = await SignInAsync(client);
        factory.Check = _ => throw new OperationCanceledException("cancelled by something other than the client");
        var from = factory.Sink.Events.Count;

        var response = await client.GetAsync("/api/me", token);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        ErrorsSince(from).ShouldNotBeEmpty();
    }

    [SqlServerFact]
    public async Task A_valid_session_is_let_through_and_an_ended_one_is_a_401()
    {
        // The control: the same double, answering normally, shows both ways the check can answer.
        var client = factory.NewClient();
        var token = await SignInAsync(client);

        factory.Check = _ => Task.FromResult(true);
        (await client.GetAsync("/api/me", token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        factory.Check = _ => Task.FromResult(false);
        (await client.GetAsync("/api/me", token)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
