using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

/// <summary>A pool of only 6 connections and a 4 second wait for one, so a drained pool shows up in seconds, not minutes.</summary>
public sealed class SmallPoolApiFactory : ApiFactory
{
    public CollectingSink Sink { get; } = new();

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => DatabaseConnectionString is null
        ? new Dictionary<string, string?>()
        : new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = new SqlConnectionStringBuilder(DatabaseConnectionString) { MaxPoolSize = 6, ConnectTimeout = 4 }.ConnectionString,
        };

    protected override void ConfigureExtraServices(IServiceCollection services) => services.AddSingleton<ILogEventSink>(Sink);
}

/// <summary>
/// The session check of every authenticated request is a database read of the user's row. If a client that has gone away cannot
/// cancel it, the read keeps its pooled connection until the row is free: during a database stall (a lock on that row) a burst
/// of abandoned requests drains the pool and every OTHER user's requests fail too (measured: 201 of 300 requests ended 500 with
/// pool timeouts and 1,005 Error lines, where a cancellable check left other users at a 7 ms median).
/// </summary>
public class AbandonedSessionCheckTests(SmallPoolApiFactory factory) : IClassFixture<SmallPoolApiFactory>
{
    [SqlServerFact]
    public async Task Abandoned_requests_stuck_on_one_users_row_do_not_starve_everybody_elses_requests()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var viewer = await client.TokenForAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        (await client.GetAsync("/api/me", admin)).StatusCode.ShouldBe(HttpStatusCode.OK); // warm-up
        (await client.GetAsync("/api/me", viewer)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var adminId = (await ApiClient.ReadJsonAsync(await client.GetAsync("/api/me", admin))).GetProperty("id").GetGuid();

        // The Admin's row is locked (something external: maintenance, a long operation). Their session checks wait inside SQL Server.
        await using var rowLock = await TableLock.HoldRowAsync(factory.DatabaseConnectionString!, "AspNetUsers", "UserName", adminId);
        var from = factory.Sink.Events.Count;

        var aborts = Enumerable.Range(0, 15).Select(_ => new CancellationTokenSource()).ToList();
        var abandoned = aborts.Select(abort =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            return client.Http.SendAsync(request, abort.Token);
        }).ToList();

        await rowLock.WaitUntilSomethingIsBlockedAsync(); // checks are in flight inside SQL Server (more than the pool holds)
        await Task.Delay(500);
        foreach (var abort in aborts)
        {
            await abort.CancelAsync(); // every client gives up
        }

        // While the Admin's row is STILL locked, the Viewer's request (a different row) must be served promptly.
        var viewerCall = client.GetAsync("/api/me", viewer);
        var finished = await Task.WhenAny(viewerCall, Task.Delay(TimeSpan.FromSeconds(3)));

        finished.ShouldBe(viewerCall, "abandoned session checks are still holding the connection pool");
        (await viewerCall).StatusCode.ShouldBe(HttpStatusCode.OK);

        foreach (var call in abandoned)
        {
            try
            {
                using var ignored = await call;
            }
            catch (OperationCanceledException)
            {
                // the client gave up, as intended
            }
        }

        await rowLock.ReleaseAsync();
        factory.Sink.Events.Skip(from).Where(e => e.Level >= LogEventLevel.Error)
            .Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)).ShouldBeEmpty();
        foreach (var abort in aborts)
        {
            abort.Dispose();
        }
    }
}
