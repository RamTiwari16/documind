using System.Data.Common;
using DocuMind.Api.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Stands in for SqlClient's "Operation cancelled by user" (a DbException, not an OperationCanceledException).</summary>
public sealed class FakeDbException() : DbException("Operation cancelled by user.");

/// <summary>An endpoint that waits for the client to go away and then fails the way a cancelled SQL command fails.</summary>
public sealed class AbortProbeEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/test/db-abort", async (HttpContext context) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // the client went away, as intended
            }

            throw new FakeDbException();
        }).AllowAnonymous();
}

public sealed class AbortProbeApiFactory : ApiFactory
{
    public AbortProbeApiFactory() => AddEndpointModule<AbortProbeEndpoints>();

    public CollectingSink Sink { get; } = new();

    protected override bool UseDatabase => false;

    protected override void ConfigureExtraServices(IServiceCollection services) => services.AddSingleton<ILogEventSink>(Sink);
}

/// <summary>
/// A client that cancels a request must not turn into an Error log and a 5xx (anybody can produce those at will, and a real
/// outage would hide in them), while a genuine failure stays an error. Found in the round-4 review: aborted logins logged an
/// unhandled SqlException in about 5-11% of cases.
/// </summary>
public class ClientAbortTests(AbortProbeApiFactory factory) : IClassFixture<AbortProbeApiFactory>
{
    private static ClientAbortedExceptionHandler Handler() => new(NullLogger<ClientAbortedExceptionHandler>.Instance);

    private static DefaultHttpContext ContextAbortedBy(CancellationTokenSource? abort)
    {
        var context = new DefaultHttpContext();
        if (abort is not null)
        {
            context.RequestAborted = abort.Token;
        }

        return context;
    }

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(FakeDbException))]
    public async Task A_cancellation_or_database_error_after_the_client_went_away_is_quietly_labelled_499(Type exceptionType)
    {
        using var abort = new CancellationTokenSource();
        await abort.CancelAsync();
        var context = ContextAbortedBy(abort);

        var handled = await Handler().TryHandleAsync(context, (Exception)Activator.CreateInstance(exceptionType)!, CancellationToken.None);

        handled.ShouldBeTrue();
        context.Response.StatusCode.ShouldBe(499);
    }

    [Fact]
    public async Task Any_other_exception_is_still_an_error_even_when_the_client_went_away()
    {
        using var abort = new CancellationTokenSource();
        await abort.CancelAsync();

        var handled = await Handler().TryHandleAsync(ContextAbortedBy(abort), new InvalidOperationException("a real bug"), CancellationToken.None);

        handled.ShouldBeFalse();
    }

    [Fact]
    public async Task A_database_error_while_the_client_is_still_there_is_still_an_error()
    {
        using var stillConnected = new CancellationTokenSource();

        var handled = await Handler().TryHandleAsync(ContextAbortedBy(stillConnected), new FakeDbException(), CancellationToken.None);

        handled.ShouldBeFalse();
    }

    [Fact]
    public async Task An_aborted_request_that_fails_in_the_database_layer_logs_no_error_and_is_recorded_as_499()
    {
        var client = factory.NewClient();
        using var abort = new CancellationTokenSource();
        abort.CancelAfter(150);

        try
        {
            using var response = await client.Http.GetAsync("/test/db-abort", abort.Token);
        }
        catch (OperationCanceledException)
        {
            // the client gave up, as intended
        }

        // The server finishes the request after the client has gone: wait for its request-log line.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        LogEvent? finished = null;
        while (finished is null && DateTime.UtcNow < deadline)
        {
            finished = factory.Sink.Events.FirstOrDefault(e =>
                e.Properties.TryGetValue("RequestPath", out var path) && path.ToString().Contains("/test/db-abort", StringComparison.Ordinal)
                && e.Properties.ContainsKey("StatusCode"));
            await Task.Delay(25);
        }

        finished.ShouldNotBeNull("the request log line never appeared");
        finished.Properties["StatusCode"].ToString().ShouldBe("499");
        factory.Sink.Events.Where(e => e.Level >= LogEventLevel.Error).ShouldBeEmpty();
    }
}
