using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Several app instances live in one test process. Serilog keeps a process-wide static logger, and by default each host assigns
/// its own to it, and closes it (replacing it with a silent one) when the host is disposed. The framework creates loggers for
/// some categories per request (JwtBearer) and for others when the host starts (the exception-handler middleware), and a logger
/// created while the static one belongs to ANOTHER host, or has been closed, writes to a logger without this host's sinks. Tests
/// that assert "an Error was logged" or "no Error was logged" then passed or failed depending on which hosts happened to start and
/// stop around them in the same run. Program.cs keeps the static logger out of it.
/// </summary>
public class LogIsolationTests(ScriptedSessionApiFactory factory) : IClassFixture<ScriptedSessionApiFactory>
{
    [SqlServerFact]
    public async Task A_host_started_later_in_the_process_does_not_take_over_the_framework_log_lines_of_this_one()
    {
        var client = factory.NewClient(); // this host is built now
        var token = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);

        // A second host starts after this one and is disposed again (which, when a host sets the static logger, replaces it with a
        // silent one). JwtBearer creates its logger per request, so it is the framework line that shows whether this host still
        // owns its log.
        var other = new NoDatabaseApiFactory();
        await ((IAsyncLifetime)other).InitializeAsync();
        _ = other.NewClient(); // creating the client is what builds that host

        await ((IAsyncLifetime)other).DisposeAsync();

        factory.Check = _ => throw SqlExceptionFactory.Create((208, 16));
        var from = factory.Sink.Events.Count;
        (await client.GetAsync("/api/me", token)).StatusCode.ShouldBe(HttpStatusCode.InternalServerError);

        factory.Sink.Events.Skip(from)
            .Where(e => e.Level >= LogEventLevel.Error)
            .Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture))
            .ShouldContain(
                message => message.Contains("Exception occurred while processing message", StringComparison.OrdinalIgnoreCase),
                "JwtBearer's own Error line for the fault did not reach THIS host's log");
    }
}
