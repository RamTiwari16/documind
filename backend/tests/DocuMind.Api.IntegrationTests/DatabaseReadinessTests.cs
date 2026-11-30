using System.Net;
using System.Net.Sockets;
using DocuMind.Application.Audit;
using DocuMind.Infrastructure.Audit;
using DocuMind.Infrastructure.Documents;
using DocuMind.Infrastructure.Messaging;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// The start-up gate (ADR-022): the hosted jobs that use the database wait until the start-up migrations are over. The jobs start
/// BEFORE the initializer (hosted services start in registration order), so without the gate the outbox dispatcher queried
/// OutboxMessages before the table existed. Pure in-process logic: a counting scope factory stands in for the database.
/// </summary>
public class DatabaseReadinessTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(400);

    [Fact]
    public async Task A_waiter_is_released_only_when_the_database_becomes_ready()
    {
        var readiness = new DatabaseReadiness();

        var waiting = readiness.WaitUntilReadyAsync(CancellationToken.None);
        await Task.Delay(100);
        waiting.IsCompleted.ShouldBeFalse();
        readiness.IsReady.ShouldBeFalse();

        readiness.MarkReady();

        (await waiting.WaitAsync(Patience)).ShouldBeTrue();
        readiness.IsReady.ShouldBeTrue();
    }

    [Fact]
    public async Task A_waiter_that_comes_after_the_database_is_ready_does_not_wait()
    {
        var readiness = new DatabaseReadiness();
        readiness.MarkReady();

        (await readiness.WaitUntilReadyAsync(CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_waiter_stops_waiting_when_it_is_cancelled_and_is_not_told_the_database_is_ready()
    {
        var readiness = new DatabaseReadiness();
        using var cancellation = new CancellationTokenSource();

        var waiting = readiness.WaitUntilReadyAsync(cancellation.Token);
        await cancellation.CancelAsync();

        (await waiting.WaitAsync(Patience)).ShouldBeFalse();
        readiness.IsReady.ShouldBeFalse();
    }

    [Fact]
    public async Task A_waiter_is_told_to_give_up_when_the_start_up_database_work_failed()
    {
        var readiness = new DatabaseReadiness();
        var waiting = readiness.WaitUntilReadyAsync(CancellationToken.None);

        readiness.MarkFailed();
        readiness.MarkReady(); // too late: the first outcome stands

        (await waiting.WaitAsync(Patience)).ShouldBeFalse();
        readiness.IsReady.ShouldBeFalse();
    }

    [Fact]
    public async Task The_database_is_ready_at_once_when_migrations_are_off_and_nothing_is_seeded()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        var hosted = new DatabaseInitializerHostedService(Initializer(scopes, migrate: false), readiness);

        await hosted.StartAsync(CancellationToken.None);

        readiness.IsReady.ShouldBeTrue();
        scopes.Created.ShouldBe(0, "with nothing to do the database is not touched at all");
    }

    [Fact]
    public async Task A_failed_start_up_database_step_fails_the_start_and_keeps_the_jobs_waiting_off_the_database()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        var hosted = new DatabaseInitializerHostedService(Initializer(scopes, migrate: true), readiness);

        await Should.ThrowAsync<InvalidOperationException>(() => hosted.StartAsync(CancellationToken.None));

        readiness.IsReady.ShouldBeFalse();
        (await readiness.WaitUntilReadyAsync(CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_outbox_dispatcher_does_not_touch_the_database_until_it_is_ready_and_then_starts()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        using var job = new OutboxDispatcherJob(
            scopes,
            Options.Create(new DocumentOptions { BackgroundJobs = true, DispatchInterval = TimeSpan.FromMilliseconds(100) }),
            readiness,
            NullLogger<OutboxDispatcherJob>.Instance);

        await job.StartAsync(CancellationToken.None);
        await Task.Delay(Settle);
        scopes.Created.ShouldBe(0, "the migrations have not finished");

        readiness.MarkReady();

        await WaitUntilAsync(() => scopes.Created > 0);
        await job.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_stuck_document_sweeper_does_not_touch_the_database_until_it_is_ready_and_then_starts()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        using var job = new StuckDocumentSweeperJob(
            scopes,
            Options.Create(new DocumentOptions { BackgroundJobs = true, SweepInterval = TimeSpan.FromMilliseconds(100) }),
            readiness,
            NullLogger<StuckDocumentSweeperJob>.Instance);

        await job.StartAsync(CancellationToken.None);
        await Task.Delay(Settle);
        scopes.Created.ShouldBe(0, "the migrations have not finished");

        readiness.MarkReady();

        await WaitUntilAsync(() => scopes.Created > 0);
        await job.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_audit_retention_job_does_not_touch_the_database_until_it_is_ready_and_then_starts()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        using var job = new AuditRetentionJob(
            scopes,
            Options.Create(new AuditOptions { RetentionDays = 90, BackgroundJobs = true, PurgeInterval = TimeSpan.FromMilliseconds(100) }),
            readiness,
            NullLogger<AuditRetentionJob>.Instance);

        await job.StartAsync(CancellationToken.None);
        await Task.Delay(Settle);
        scopes.Created.ShouldBe(0, "the migrations have not finished");

        readiness.MarkReady();

        await WaitUntilAsync(() => scopes.Created > 0);
        await job.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_job_that_is_still_waiting_stops_cleanly_on_shutdown_without_ever_touching_the_database()
    {
        var scopes = new CountingScopeFactory();
        using var job = new OutboxDispatcherJob(
            scopes,
            Options.Create(new DocumentOptions { BackgroundJobs = true, DispatchInterval = TimeSpan.FromMilliseconds(100) }),
            new DatabaseReadiness(),
            NullLogger<OutboxDispatcherJob>.Instance);

        await job.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        job.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await job.StopAsync(CancellationToken.None).WaitAsync(Patience);

        job.ExecuteTask.IsCompletedSuccessfully.ShouldBeTrue(); // a shutdown is not a fault
        scopes.Created.ShouldBe(0);
    }

    [Fact]
    public async Task A_job_ends_without_running_when_the_start_up_database_work_failed()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        using var job = new OutboxDispatcherJob(
            scopes,
            Options.Create(new DocumentOptions { BackgroundJobs = true, DispatchInterval = TimeSpan.FromMilliseconds(100) }),
            readiness,
            NullLogger<OutboxDispatcherJob>.Instance);
        await job.StartAsync(CancellationToken.None);

        readiness.MarkFailed();

        (await Task.WhenAny(job.ExecuteTask!, Task.Delay(Patience))).ShouldBe(job.ExecuteTask);
        scopes.Created.ShouldBe(0);
    }

    [Fact]
    public async Task The_status_consumer_does_not_touch_the_broker_or_the_database_until_it_is_ready_and_then_connects()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        await using var broker = new BrokerProbe();
        await using var connection = new RabbitMqConnection(broker.Options);
        await using var publisher = new RabbitMqPublisher(connection);
        using var consumer = StatusConsumer(connection, publisher, scopes, broker, readiness);

        await consumer.StartAsync(CancellationToken.None);
        await Task.Delay(Settle);
        broker.Connections.ShouldBe(0, "the migrations have not finished");
        scopes.Created.ShouldBe(0, "the migrations have not finished");

        readiness.MarkReady();

        await WaitUntilAsync(() => broker.Connections > 0);
        scopes.Created.ShouldBe(0, "no message was delivered, so the database is still untouched");

        // Not stopped with StopAsync here: the broker client's handshake against a peer that drops the connection ignores the
        // cancellation until its own 20 s timeout. Disposing the consumer cancels it and the test is over.
    }

    [Fact]
    public async Task The_status_consumer_stops_cleanly_on_shutdown_while_still_waiting_without_touching_the_broker_or_the_database()
    {
        var scopes = new CountingScopeFactory();
        await using var broker = new BrokerProbe();
        await using var connection = new RabbitMqConnection(broker.Options);
        await using var publisher = new RabbitMqPublisher(connection);
        using var consumer = StatusConsumer(connection, publisher, scopes, broker, new DatabaseReadiness());

        await consumer.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        consumer.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await consumer.StopAsync(CancellationToken.None).WaitAsync(Patience);

        consumer.ExecuteTask.IsCompletedSuccessfully.ShouldBeTrue(); // a shutdown is not a fault
        broker.Connections.ShouldBe(0);
        scopes.Created.ShouldBe(0);
    }

    [Fact]
    public async Task The_status_consumer_ends_without_running_when_the_start_up_database_work_failed()
    {
        var scopes = new CountingScopeFactory();
        var readiness = new DatabaseReadiness();
        await using var broker = new BrokerProbe();
        await using var connection = new RabbitMqConnection(broker.Options);
        await using var publisher = new RabbitMqPublisher(connection);
        using var consumer = StatusConsumer(connection, publisher, scopes, broker, readiness);
        await consumer.StartAsync(CancellationToken.None);

        readiness.MarkFailed();

        (await Task.WhenAny(consumer.ExecuteTask!, Task.Delay(Patience))).ShouldBe(consumer.ExecuteTask);
        consumer.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue(); // ends quietly: no fault, no retry loop
        await Task.Delay(Settle);
        broker.Connections.ShouldBe(0);
        scopes.Created.ShouldBe(0);
    }

    private static IngestionStatusConsumer StatusConsumer(
        RabbitMqConnection connection,
        RabbitMqPublisher publisher,
        IServiceScopeFactory scopes,
        BrokerProbe broker,
        DatabaseReadiness readiness) => new(
        connection,
        publisher,
        scopes,
        broker.Options,
        readiness,
        NullLogger<IngestionStatusConsumer>.Instance);

    private static DatabaseInitializer Initializer(IServiceScopeFactory scopes, bool migrate) => new(
        scopes,
        Options.Create(new DatabaseOptions { MigrateOnStartup = migrate }),
        Options.Create(new SeedOptions()),
        NullLogger<DatabaseInitializer>.Instance);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("the job did not start after the database became ready");
            await Task.Delay(20);
        }
    }

    /// <summary>Counts the scopes the code asks for, and refuses to give one: no database is involved.</summary>
    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        private int _created;

        public int Created => Volatile.Read(ref _created);

        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _created);
            throw new InvalidOperationException("No database in this test.");
        }
    }

    /// <summary>
    /// A local port that stands in for the broker: it accepts a TCP connection and drops it at once (so a connection attempt fails
    /// fast, no real broker needed) and counts how many were made. A consumer that has not been told to start must make none.
    /// </summary>
    private sealed class BrokerProbe : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private int _connections;

        public BrokerProbe()
        {
            _listener.Start();
            Options = Microsoft.Extensions.Options.Options.Create(new RabbitMqOptions
            {
                Enabled = true,
                HostName = IPAddress.Loopback.ToString(),
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
                UserName = "probe",
                Password = "probe",
            });
            _accepting = AcceptAsync();
        }

        public IOptions<RabbitMqOptions> Options { get; }

        public int Connections => Volatile.Read(ref _connections);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // the probe was shut down
            }
        }
    }
}

/// <summary>The gate on the real host: migrations off, so the initializer (registered after the jobs) opens it at once.</summary>
public class DatabaseReadinessHostTests(NoDatabaseApiFactory factory) : IClassFixture<NoDatabaseApiFactory>
{
    [Fact]
    public void A_database_free_host_is_ready_because_migrations_are_off()
    {
        factory.Services.GetRequiredService<DatabaseReadiness>().IsReady.ShouldBeTrue();
    }
}

/// <summary>The gate on a real host that migrates at start-up.</summary>
public class DatabaseReadinessMigratingHostTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [SqlServerFact]
    public void A_host_that_migrates_at_start_up_is_ready_once_it_has_started()
    {
        factory.Services.GetRequiredService<DatabaseReadiness>().IsReady.ShouldBeTrue();
    }
}
