using System.Text;
using System.Text.Json;
using DocuMind.Application.Documents;
using DocuMind.Domain.Documents;
using DocuMind.Infrastructure.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace DocuMind.Api.IntegrationTests;

/// <summary>The API wired to a real broker: the real publisher, the real consumer and the dispatcher job.</summary>
public sealed class BrokerApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings
    {
        get
        {
            var broker = RabbitMqTestHost.Settings;
            return new Dictionary<string, string?>
            {
                ["RabbitMq:Enabled"] = "true",
                ["RabbitMq:HostName"] = broker.Host,
                ["RabbitMq:Port"] = broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["RabbitMq:UserName"] = broker.User,
                ["RabbitMq:Password"] = broker.Password,
                ["Documents:BackgroundJobs"] = "true",
                ["Documents:DispatchInterval"] = "00:00:00.200",
            };
        }
    }
}

/// <summary>
/// ADR-007 against a real RabbitMQ: topology, persistent publishing with confirms, an unroutable message failing loudly, a status
/// event reaching the API through the consumer, and an unreadable event ending in the dead-letter queue. These cannot run
/// without a broker (set DOCUMIND_TEST_RABBITMQ or have Docker); CI runs them and requires that it can.
/// </summary>
[Collection(OneBrokerAtATime.Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The connection and publisher are disposed in DisposeAsync (IAsyncLifetime).")]
public class RabbitMqBrokerTests : IAsyncLifetime
{
    private readonly RabbitMqConnection _connection;
    private readonly RabbitMqPublisher _publisher;
    private IChannel _channel = null!;

    public RabbitMqBrokerTests()
    {
        var broker = RabbitMqTestHost.IsAvailable(out _) ? RabbitMqTestHost.Settings : new RabbitMqTestHost.BrokerSettings("localhost", 5672, "x", "x");
        _connection = new RabbitMqConnection(Options.Create(new RabbitMqOptions
        {
            HostName = broker.Host,
            Port = broker.Port,
            UserName = broker.User,
            Password = broker.Password,
        }));
        _publisher = new RabbitMqPublisher(_connection);
    }

    public async Task InitializeAsync()
    {
        if (!RabbitMqTestHost.IsAvailable(out _))
        {
            return;
        }

        _channel = await (await _connection.GetAsync(CancellationToken.None)).CreateChannelAsync();
        await RabbitMqTopology.DeclareAsync(_channel, CancellationToken.None);
        foreach (var queue in AllQueues)
        {
            await _channel.QueuePurgeAsync(queue);
        }
    }

    public async Task DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
        }

        await _publisher.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static readonly string[] AllQueues =
    [
        RabbitMqTopology.IngestionQueue, RabbitMqTopology.StatusQueue,
        RabbitMqTopology.IngestionQueue + ".dlq", RabbitMqTopology.StatusQueue + ".dlq",
    ];

    private async Task<BasicGetResult?> GetAsync(string queue, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var result = await _channel.BasicGetAsync(queue, autoAck: true);
            if (result is not null)
            {
                return result;
            }

            await Task.Delay(100);
        }

        return null;
    }

    [RabbitMqFact]
    public async Task The_topology_is_declared_twice_without_complaint_and_every_queue_exists()
    {
        await RabbitMqTopology.DeclareAsync(_channel, CancellationToken.None);
        await RabbitMqTopology.DeclareAsync(_channel, CancellationToken.None);

        foreach (var queue in AllQueues)
        {
            (await _channel.QueueDeclarePassiveAsync(queue)).QueueName.ShouldBe(queue);
        }
    }

    [RabbitMqFact]
    public async Task A_published_upload_reaches_the_ingestion_queue_persistent_with_its_correlation_id()
    {
        const string payload = """{"documentId":"5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11"}""";

        await _publisher.PublishAsync(IngestionRouting.Uploaded, payload, "corr-1", CancellationToken.None);

        var received = await GetAsync(RabbitMqTopology.IngestionQueue);
        received.ShouldNotBeNull();
        Encoding.UTF8.GetString(received.Body.Span).ShouldBe(payload);
        received.BasicProperties.ContentType.ShouldBe("application/json");
        received.BasicProperties.DeliveryMode.ShouldBe(DeliveryModes.Persistent);
        RabbitMqHeaders.CorrelationId(received.BasicProperties.Headers).ShouldBe("corr-1");
        received.RoutingKey.ShouldBe(IngestionRouting.Uploaded);
    }

    [RabbitMqFact]
    public async Task A_delete_goes_to_the_same_queue_as_an_upload_in_publishing_order()
    {
        await _publisher.PublishAsync(IngestionRouting.Uploaded, """{"documentId":"a"}""", null, CancellationToken.None);
        await _publisher.PublishAsync(IngestionRouting.Deleted, """{"documentId":"a"}""", null, CancellationToken.None);

        (await GetAsync(RabbitMqTopology.IngestionQueue))!.RoutingKey.ShouldBe(IngestionRouting.Uploaded);
        (await GetAsync(RabbitMqTopology.IngestionQueue))!.RoutingKey.ShouldBe(IngestionRouting.Deleted);
    }

    [RabbitMqFact]
    public async Task A_message_that_no_queue_accepts_fails_loudly_instead_of_vanishing()
    {
        await Should.ThrowAsync<Exception>(() =>
            _publisher.PublishAsync("document.nobody_listens", "{}", null, CancellationToken.None));

        // and the publisher recovers for the next message
        await _publisher.PublishAsync(IngestionRouting.Deleted, """{"documentId":"b"}""", null, CancellationToken.None);
        (await GetAsync(RabbitMqTopology.IngestionQueue)).ShouldNotBeNull();
    }
}

/// <summary>The whole loop on one broker: upload through the API, the dispatcher publishes, a status event comes back.</summary>
[Collection(OneBrokerAtATime.Name)]
public class DocumentBrokerRoundTripTests(BrokerApiFactory factory) : IClassFixture<BrokerApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;
    private IConnection _connection = null!;
    private IChannel _channel = null!;

    public async Task InitializeAsync()
    {
        if (!RabbitMqTestHost.IsAvailable(out _) || !SqlServerTestHost.IsAvailable(out _))
        {
            return;
        }

        _world = await SeededWorld.LoadAsync(factory);
        var broker = RabbitMqTestHost.Settings;
        _connection = await new ConnectionFactory { HostName = broker.Host, Port = broker.Port, UserName = broker.User, Password = broker.Password }
            .CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();
        await RabbitMqTopology.DeclareAsync(_channel, CancellationToken.None);
        await _channel.QueuePurgeAsync(RabbitMqTopology.IngestionQueue);
        await _channel.QueuePurgeAsync(RabbitMqTopology.StatusQueue + ".dlq");
    }

    public async Task DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private async Task<DocumentSummary> Document(Guid id) =>
        await ApiClient.ReadAsync<DocumentSummary>(await _world.Client.GetAsync($"/api/documents/{id}", _world.Admin.Token));

    private async Task<DocumentSummary> UntilAsync(Guid id, Func<DocumentSummary, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var document = await Document(id);
        while (!done(document) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
            document = await Document(id);
        }

        return document;
    }

    private Task PublishToExchangeAsync(string routingKey, string json) =>
        _channel.BasicPublishAsync(
            RabbitMqTopology.Exchange, routingKey, mandatory: true,
            new BasicProperties { ContentType = "application/json", DeliveryMode = DeliveryModes.Persistent },
            Encoding.UTF8.GetBytes(json)).AsTask();

    [BrokerAndSqlServerFact]
    public async Task An_upload_is_published_to_the_worker_queue_and_the_workers_answer_makes_it_ready()
    {
        var uploaded = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "round-trip.pdf");

        (await UntilAsync(uploaded.Id, d => d.Status == DocumentStatus.Processing)).Status.ShouldBe(DocumentStatus.Processing);
        var sent = await _channel.BasicGetAsync(RabbitMqTopology.IngestionQueue, autoAck: true);
        sent.ShouldNotBeNull();
        JsonDocument.Parse(sent.Body.ToArray()).RootElement.GetProperty("documentId").GetGuid().ShouldBe(uploaded.Id);

        await PublishToExchangeAsync(IngestionRouting.Ingested, $$"""{"documentId":"{{uploaded.Id}}","chunkCount":9,"injectionFlags":["role_override"]}""");

        var ready = await UntilAsync(uploaded.Id, d => d.Status == DocumentStatus.Ready);
        ready.ChunkCount.ShouldBe(9);
        ready.InjectionFlagged.ShouldBe(true); // the Admin sees it
    }

    [BrokerAndSqlServerFact]
    public async Task A_failed_event_fails_the_document_with_the_workers_error_code()
    {
        var uploaded = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "will-fail.pdf");
        await UntilAsync(uploaded.Id, d => d.Status == DocumentStatus.Processing);

        await PublishToExchangeAsync(IngestionRouting.Failed, $$"""{"documentId":"{{uploaded.Id}}","errorCode":"Pdf.Encrypted","message":"The PDF is password protected."}""");

        var failed = await UntilAsync(uploaded.Id, d => d.Status == DocumentStatus.Failed);
        failed.ErrorCode.ShouldBe("Pdf.Encrypted");
    }

    [BrokerAndSqlServerFact]
    public async Task A_status_event_that_cannot_be_read_ends_in_the_dead_letter_queue()
    {
        await PublishToExchangeAsync(IngestionRouting.Ingested, "this is not json");

        BasicGetResult? dead = null;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (dead is null && DateTime.UtcNow < deadline)
        {
            dead = await _channel.BasicGetAsync(RabbitMqTopology.StatusQueue + ".dlq", autoAck: true);
            if (dead is null)
            {
                await Task.Delay(150);
            }
        }

        dead.ShouldNotBeNull();
        Encoding.UTF8.GetString(dead.Body.Span).ShouldBe("this is not json");
    }
}
