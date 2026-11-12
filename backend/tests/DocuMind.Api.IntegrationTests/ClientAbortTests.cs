using System.Data;
using System.Data.Common;
using System.Net.Http.Headers;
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

/// <summary>A database exception that is not SqlClient's and not a cancellation (used for the handler's unit-level decisions).</summary>
public sealed class FakeDbException() : DbException("A database fault that is not a cancellation.");

/// <summary>
/// Test-only endpoints that put a REAL database command in flight, so a test can cancel or fail it for real:
/// a save and a transaction tied to the request's token (stuck on a table lock), and a save that is NOT tied to it
/// (so it outlives the client and ends with SQL Server's own lock-timeout error 1222, a genuine fault).
/// </summary>
public sealed class AbortProbeEndpoints : IEndpointModule
{
    /// <summary>Set when the lock-timeout probe fails: true if the request had already been aborted at that moment.</summary>
    private static volatile bool _faultSawAbortedRequest;

    public static string LastFault { get; set; } = string.Empty;

    private static string DescribeChain(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            parts.Add(current is SqlException sql ? $"SqlException[{string.Join(',', sql.Errors.Cast<SqlError>().Select(e => e.Number))}]" : current.GetType().Name);
        }

        return string.Join(" > ", parts);
    }

    public static bool FaultSawAbortedRequest
    {
        get => _faultSawAbortedRequest;
        set => _faultSawAbortedRequest = value;
    }

    private static AuditLog Row() => AuditLog.Record(DateTimeOffset.UtcNow, null, "test.probe", AuditOutcome.Success, null, null, null, null);

    public void Map(IEndpointRouteBuilder app)
    {
        // A real EF Core save with the request's token. While another connection holds a table lock it is stuck inside SQL
        // Server, and cancelling it makes SqlClient raise its "Operation cancelled by user" error, wrapped by EF Core.
        app.MapPost("/test/blocked-save", async (HttpContext context, AppDbContext db) =>
        {
            db.AuditLogs.Add(Row());
            await db.SaveChangesAsync(context.RequestAborted);
            return Results.Ok();
        }).AllowAnonymous();

        // The same inside an explicit Serializable transaction, as the admin handlers do.
        app.MapPost("/test/blocked-transaction", async (HttpContext context, AppDbContext db) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
            db.AuditLogs.Add(Row());
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.Ok();
        }).AllowAnonymous();

        // A save that does not listen to the client: if the client has gone, it still runs into SQL Server's own lock timeout
        // (error 1222 after 600 ms). That is a real database fault, whether or not the request was aborted.
        app.MapPost("/test/lock-timeout-save", async (HttpContext context, AppDbContext db) =>
        {
            try
            {
                await db.Database.OpenConnectionAsync(CancellationToken.None);
                await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 600", CancellationToken.None);
                db.AuditLogs.Add(Row());
                await db.SaveChangesAsync(CancellationToken.None);
                return Results.Ok();
            }
            catch (Exception exception)
            {
                FaultSawAbortedRequest = context.RequestAborted.IsCancellationRequested; // was the client already gone?
                LastFault = DescribeChain(exception);
                throw;
            }
        }).AllowAnonymous();
    }
}

public sealed class AbortProbeApiFactory : ApiFactory
{
    public AbortProbeApiFactory() => AddEndpointModule<AbortProbeEndpoints>();

    public CollectingSink Sink { get; } = new();

    protected override void ConfigureExtraServices(IServiceCollection services) => services.AddSingleton<ILogEventSink>(Sink);
}

/// <summary>Holds an exclusive lock on one table from a second connection, so commands that touch the table wait inside SQL Server.</summary>
public sealed class TableLock : IAsyncDisposable
{
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;

    private TableLock(SqlConnection connection, SqlTransaction transaction, int sessionId)
    {
        _connection = connection;
        _transaction = transaction;
        SessionId = sessionId;
    }

    public int SessionId { get; }

    public static Task<TableLock> HoldAsync(string connectionString, string table) =>
        CreateAsync(connectionString, $"SELECT COUNT(*) FROM {table} WITH (TABLOCKX, HOLDLOCK)", null);

    /// <summary>Holds an exclusive lock on ONE row (an update of a column to itself) so only reads of that row wait.</summary>
    public static Task<TableLock> HoldRowAsync(string connectionString, string table, string column, Guid id) =>
        CreateAsync(connectionString, $"UPDATE {table} SET {column} = {column} WHERE Id = @id", id);

    private static async Task<TableLock> CreateAsync(string connectionString, string statement, Guid? id)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var hold = new SqlCommand(statement, connection, transaction))
        {
            if (id is { } rowId)
            {
                hold.Parameters.AddWithValue("@id", rowId);
            }

            await hold.ExecuteNonQueryAsync();
        }

        await using var spid = new SqlCommand("SELECT @@SPID", connection, transaction);
        return new TableLock(connection, transaction, Convert.ToInt32(await spid.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Waits until some command is really blocked behind this lock (so a test acts on a command that is in flight).</summary>
    public async Task WaitUntilSomethingIsBlockedAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            await using var probe = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @spid", _connection, _transaction);
            probe.Parameters.AddWithValue("@spid", SessionId);
            if (Convert.ToInt32(await probe.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) > 0)
            {
                return;
            }

            (DateTime.UtcNow < deadline).ShouldBeTrue("nothing ever blocked behind the lock");
            await Task.Delay(25);
        }
    }

    public async Task ReleaseAsync() => await _transaction.RollbackAsync();

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}

/// <summary>
/// A client that cancels a request must not turn into an Error log and a 5xx (anybody can produce those at will, and a real
/// outage would hide in them), while a genuine failure stays an error. Found in review over several rounds: aborted logins logged
/// an unhandled SqlException; the first fix looked only at the outermost exception type; the next missed two more shapes and the
/// JwtBearer handler, which logs a cancelled session check at Error before any exception handler runs.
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
    public async Task An_exception_that_is_not_a_cancellation_is_still_an_error_even_when_the_client_went_away()
    {
        // Unit-level only: FakeDbException is not a SqlException. The real SQL Server faults are the pipeline tests below.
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

    // --- through the real pipeline, with real SQL Server commands in flight -----------------------------------------------------

    /// <summary>The Error-level (or worse) events written since an index, as readable text, so a failure says what was logged.</summary>
    private List<string> ErrorsSince(int from) => factory.Sink.Events.Skip(from).Where(e => e.Level >= LogEventLevel.Error)
        .Select(e => $"{e.Level}: {e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)} | {e.Exception?.GetType().Name}: {e.Exception?.Message.ReplaceLineEndings(" ")}")
        .ToList();

    private async Task<LogEvent?> WaitForRequestLogAsync(int from, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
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

    private async Task AbortWhileBlockedAsync(string endpoint, string table)
    {
        var client = factory.NewClient();
        (await client.Http.PostAsync(endpoint, null)).StatusCode.ShouldBe(HttpStatusCode.OK); // warm-up: connection, model

        await using var tableLock = await TableLock.HoldAsync(factory.DatabaseConnectionString!, table);
        var from = factory.Sink.Events.Count;
        using var abort = new CancellationTokenSource();
        var call = client.Http.PostAsync(endpoint, null, abort.Token);

        await tableLock.WaitUntilSomethingIsBlockedAsync(); // the command really is in flight inside SQL Server
        await abort.CancelAsync();
        try
        {
            // Bounded: a regression must fail in seconds, not after the 30 second command timeout (a TimeoutException is not caught).
            using var ignored = await call.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // the client gave up, as intended
        }

        var finished = await WaitForRequestLogAsync(from, endpoint);
        await tableLock.ReleaseAsync();

        finished.ShouldNotBeNull("the request log line never appeared");
        finished.Properties["StatusCode"].ToString().ShouldBe("499");
        ErrorsSince(from).ShouldBeEmpty();
    }

    [SqlServerFact]
    public Task A_client_that_cancels_a_real_save_stuck_in_SQL_Server_is_a_quiet_499_not_an_error() =>
        AbortWhileBlockedAsync("/test/blocked-save", "AuditLogs");

    [SqlServerFact]
    public Task A_client_that_cancels_a_real_transaction_stuck_in_SQL_Server_is_a_quiet_499_not_an_error() =>
        AbortWhileBlockedAsync("/test/blocked-transaction", "AuditLogs");

    [SqlServerFact]
    public async Task A_client_that_aborts_while_its_session_is_being_checked_on_an_authenticated_request_logs_no_error()
    {
        // The session check of every authenticated request is a database read inside the JwtBearer handler. A cancellation
        // escaping that handler is logged by JwtBearer ("Exception occurred while processing message") at Error before any
        // exception handler can classify it: any signed-in user could write Error lines at will. The check is caught inside the
        // event instead (and stays cancellable, see AbandonedSessionCheckTests).
        var client = factory.NewClient();
        var token = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        (await client.GetAsync("/api/me", token)).StatusCode.ShouldBe(HttpStatusCode.OK); // warm-up

        await using var tableLock = await TableLock.HoldAsync(factory.DatabaseConnectionString!, "AspNetUsers");
        var from = factory.Sink.Events.Count;
        const int aborts = 12;

        // SqlClient reports a cancelled command either as an OperationCanceledException or as a SqlException ("Operation cancelled
        // by user"), depending on a race inside the library, and only the SqlException is logged at Error by JwtBearer when it
        // escapes. One abort would therefore catch a regression only some of the time (measured: 40%), so it is repeated.
        for (var i = 0; i < aborts; i++)
        {
            using var abort = new CancellationTokenSource();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var call = client.Http.SendAsync(request, abort.Token);

            await tableLock.WaitUntilSomethingIsBlockedAsync();
            await Task.Delay(100); // the check is inside SQL Server now
            await abort.CancelAsync();
            try
            {
                // The check is cancellable: the request ends now, while the lock is STILL held. Bounded, so a regression (a check
                // that ignores the cancel) fails in seconds instead of hanging for the 30 second command timeout, 12 times over.
                using var ignored = await call.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // the client gave up, as intended
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (factory.Sink.Events.Skip(from).Count(e => e.Properties.TryGetValue("RequestPath", out var path)
                                                         && path.ToString().Contains("/api/me", StringComparison.Ordinal)
                                                         && e.Properties.ContainsKey("StatusCode")) < aborts
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        await tableLock.ReleaseAsync();

        ErrorsSince(from).ShouldBeEmpty();

        // Every aborted request ended as a failed sign-in (401): the cancelled check never authenticates anybody. If the catch ever
        // marked the token valid, the request would run its endpoint and be logged as a 499 instead.
        var statuses = factory.Sink.Events.Skip(from)
            .Where(e => e.Properties.TryGetValue("RequestPath", out var path) && path.ToString().Contains("/api/me", StringComparison.Ordinal)
                        && e.Properties.ContainsKey("StatusCode"))
            .Select(e => e.Properties["StatusCode"].ToString())
            .ToList();
        statuses.Count.ShouldBe(aborts);
        statuses.ShouldAllBe(status => status == "401");
    }

    [SqlServerFact]
    public async Task A_real_SQL_Server_fault_that_coincides_with_an_abort_is_still_an_error()
    {
        // The endpoint does not listen to the client: after the abort it runs into SQL Server's own lock timeout (error 1222),
        // a genuine database fault. It must be a 500 and an Error even though the request was aborted.
        var client = factory.NewClient();
        (await client.Http.PostAsync("/test/lock-timeout-save", null)).StatusCode.ShouldBe(HttpStatusCode.OK); // warm-up

        await using var tableLock = await TableLock.HoldAsync(factory.DatabaseConnectionString!, "AuditLogs");
        var from = factory.Sink.Events.Count;
        AbortProbeEndpoints.FaultSawAbortedRequest = false;
        AbortProbeEndpoints.LastFault = string.Empty;
        using var abort = new CancellationTokenSource();
        abort.CancelAfter(150); // gone long before the lock timeout fires
        try
        {
            using var response = await client.Http.PostAsync("/test/lock-timeout-save", null, abort.Token);
        }
        catch (OperationCanceledException)
        {
            // the client gave up, as intended
        }

        var finished = await WaitForRequestLogAsync(from, "/test/lock-timeout-save");
        await tableLock.ReleaseAsync();

        finished.ShouldNotBeNull("the request log line never appeared");
        finished.Properties["StatusCode"].ToString().ShouldBe("500");
        // What the probe saw is deterministic: a REAL SQL Server lock-timeout error (1222), raised after the client had gone. The
        // pipeline answered it with a 500 (not a quiet 499) and the request log recorded it at Error level.
        AbortProbeEndpoints.FaultSawAbortedRequest.ShouldBeTrue("the fault must have been raised AFTER the client had gone");
        AbortProbeEndpoints.LastFault.ShouldContain("SqlException[1222", Case.Sensitive, "the fault must be SQL Server's own lock-timeout error 1222");
        var errors = ErrorsSince(from);
        errors.ShouldNotBeEmpty("a real fault must leave an Error-level event");
        // ...and the exception-handler middleware's own line about it, with the exception. This is the line that used to go missing
        // from the test sink in about half of the full-suite runs: Serilog's process-wide static logger belonged to another host (or
        // had been closed by one) when the framework created its logger (Program.cs: preserveStaticLogger; LogIsolationTests pins it).
        errors.ShouldContain(line => line.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase),
            "the framework's exception-handler line for the fault is missing from the log");
    }
}
