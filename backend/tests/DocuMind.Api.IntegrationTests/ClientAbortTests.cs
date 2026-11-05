using System.Data.Common;
using DocuMind.Api.Http;
using DocuMind.Domain.Audit;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

/// <summary>A database error that is NOT a cancellation (a stand-in for a deadlock, a timeout or an outage).</summary>
public sealed class FakeDbException() : DbException("A real database fault.");

/// <summary>Test-only endpoints: a real save that blocks on a table lock, and one that fails like a database outage.</summary>
public sealed class AbortProbeEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        // A real EF Core save with the request's token. While another connection holds a table lock it is stuck inside SQL
        // Server, and cancelling it makes SqlClient raise its "Operation cancelled by user" error, wrapped by EF Core.
        app.MapPost("/test/blocked-save", async (HttpContext context, AppDbContext db) =>
        {
            db.AuditLogs.Add(AuditLog.Record(DateTimeOffset.UtcNow, null, "test.blocked_save", AuditOutcome.Success, null, null, null, null));
            await db.SaveChangesAsync(context.RequestAborted);
            return Results.Ok();
        }).AllowAnonymous();

        // Waits for the client to go away and then fails the way a database fault fails.
        app.MapGet("/test/db-fault-after-abort", async (HttpContext context) =>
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
}

public sealed class AbortProbeApiFactory : ApiFactory
{
    public AbortProbeApiFactory() => AddEndpointModule<AbortProbeEndpoints>();

    public CollectingSink Sink { get; } = new();

    protected override void ConfigureExtraServices(IServiceCollection services) => services.AddSingleton<ILogEventSink>(Sink);
}

/// <summary>
/// A client that cancels a request must not turn into an Error log and a 5xx (anybody can produce those at will, and a real
/// outage would hide in them), while a genuine failure stays an error. Found in review: aborted logins logged an unhandled
/// SqlException; the first fix looked only at the outermost exception type and missed what EF Core wraps around a cancelled save.
/// </summary>
public class ClientAbortTests(AbortProbeApiFactory factory) : IClassFixture<AbortProbeApiFactory>
{
    private static ClientAbortedExceptionHandler Handler() => new(NullLogger<ClientAbortedExceptionHandler>.Instance);

    private static async Task<(DefaultHttpContext Context, CancellationTokenSource Abort)> AbortedContextAsync(bool aborted)
    {
        var abort = new CancellationTokenSource();
        if (aborted)
        {
            await abort.CancelAsync();
        }

        return (new DefaultHttpContext { RequestAborted = abort.Token }, abort);
    }

    // --- the handler's decision ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cancellation_after_the_client_went_away_is_quietly_labelled_499()
    {
        var (context, abort) = await AbortedContextAsync(aborted: true);
        using var _ = abort;

        var handled = await Handler().TryHandleAsync(context, new OperationCanceledException(), CancellationToken.None);

        handled.ShouldBeTrue();
        context.Response.StatusCode.ShouldBe(499);
    }

    [Fact]
    public async Task A_cancellation_wrapped_by_the_data_layer_is_recognised_through_the_wrappers()
    {
        var (context, abort) = await AbortedContextAsync(aborted: true);
        using var _ = abort;
        var wrapped = new DbUpdateException("save failed", new InvalidOperationException("transient", new OperationCanceledException()));

        (await Handler().TryHandleAsync(context, wrapped, CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_database_fault_is_still_an_error_even_when_the_client_went_away()
    {
        var (context, abort) = await AbortedContextAsync(aborted: true);
        using var _ = abort;

        (await Handler().TryHandleAsync(context, new FakeDbException(), CancellationToken.None)).ShouldBeFalse();
        (await Handler().TryHandleAsync(context, new DbUpdateException("save failed", new FakeDbException()), CancellationToken.None)).ShouldBeFalse();
        (await Handler().TryHandleAsync(context, new InvalidOperationException("a real bug"), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task While_the_client_is_still_there_nothing_is_swallowed()
    {
        var (context, abort) = await AbortedContextAsync(aborted: false);
        using var _ = abort;

        (await Handler().TryHandleAsync(context, new OperationCanceledException(), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public void Only_cancellations_count_as_cancellations_whatever_wraps_them()
    {
        DbCancellation.IsClientCancellation(new OperationCanceledException()).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new TaskCanceledException()).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new DbUpdateException("x", new InvalidOperationException("y", new OperationCanceledException()))).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new FakeDbException()).ShouldBeFalse();
        DbCancellation.IsClientCancellation(new DbUpdateException("x", new FakeDbException())).ShouldBeFalse();
        DbCancellation.IsClientCancellation(new DbUpdateConcurrencyException()).ShouldBeFalse();
        DbCancellation.IsClientCancellation(new InvalidOperationException()).ShouldBeFalse();
    }

    // --- through the real pipeline ------------------------------------------------------------------------------------------

    private async Task<LogEvent?> WaitForRequestLogAsync(int from, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var found = factory.Sink.Events.Skip(from).FirstOrDefault(e =>
                e.Properties.TryGetValue("RequestPath", out var p) && p.ToString().Contains(path, StringComparison.Ordinal)
                && e.Properties.ContainsKey("StatusCode"));
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(25);
        }

        return null;
    }

    [SqlServerFact]
    public async Task A_client_that_cancels_a_real_save_stuck_in_SQL_Server_is_a_quiet_499_not_an_error()
    {
        var client = factory.NewClient();
        (await client.Http.PostAsync("/test/blocked-save", null)).StatusCode.ShouldBe(HttpStatusCode.OK); // warm-up: connection, model

        // Another connection holds a table lock, so the endpoint's INSERT waits inside SQL Server.
        await using var blocker = new SqlConnection(factory.DatabaseConnectionString);
        await blocker.OpenAsync();
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync();
        await using (var hold = new SqlCommand("SELECT COUNT(*) FROM AuditLogs WITH (TABLOCKX, HOLDLOCK)", blocker, transaction))
        {
            await hold.ExecuteScalarAsync();
        }

        int blockerSession;
        await using (var spid = new SqlCommand("SELECT @@SPID", blocker, transaction))
        {
            blockerSession = Convert.ToInt32(await spid.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        var from = factory.Sink.Events.Count;
        using var abort = new CancellationTokenSource();
        var call = client.Http.PostAsync("/test/blocked-save", null, abort.Token);

        // Cancel only once the INSERT really is waiting on the lock (otherwise the test would not exercise a command in flight).
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            await using var probe = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @spid", blocker, transaction);
            probe.Parameters.AddWithValue("@spid", blockerSession);
            if (Convert.ToInt32(await probe.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) > 0)
            {
                break;
            }

            (DateTime.UtcNow < deadline).ShouldBeTrue("the save never reached the lock");
            await Task.Delay(25);
        }

        await abort.CancelAsync();
        try
        {
            using var ignored = await call;
        }
        catch (OperationCanceledException)
        {
            // the client gave up, as intended
        }

        var finished = await WaitForRequestLogAsync(from, "/test/blocked-save");
        await transaction.RollbackAsync();

        finished.ShouldNotBeNull("the request log line never appeared");
        finished.Properties["StatusCode"].ToString().ShouldBe("499");
        factory.Sink.Events.Skip(from).Where(e => e.Level >= LogEventLevel.Error).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task A_database_fault_that_coincides_with_an_abort_is_still_logged_as_an_error()
    {
        var client = factory.NewClient();
        var from = factory.Sink.Events.Count;
        using var abort = new CancellationTokenSource();
        abort.CancelAfter(150);

        try
        {
            using var response = await client.Http.GetAsync("/test/db-fault-after-abort", abort.Token);
        }
        catch (OperationCanceledException)
        {
            // the client gave up, as intended
        }

        var finished = await WaitForRequestLogAsync(from, "/test/db-fault-after-abort");

        finished.ShouldNotBeNull("the request log line never appeared");
        finished.Properties["StatusCode"].ToString().ShouldBe("500");
        factory.Sink.Events.Skip(from).ShouldContain(e => e.Level >= LogEventLevel.Error);
    }
}
