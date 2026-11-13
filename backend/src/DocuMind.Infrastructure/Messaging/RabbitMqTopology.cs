using DocuMind.Application.Documents;
using RabbitMQ.Client;

namespace DocuMind.Infrastructure.Messaging;

/// <summary>
/// The exchanges and queues of ADR-007. The Python worker declares the same names and arguments (declarations are idempotent, so
/// whichever side starts first creates them). Every work queue is a quorum queue with a dead-letter exchange; its dead-letter
/// queue is bound by the work queue's own name. <c>x-delivery-limit</c> is only a backstop against crash loops: the attempts of
/// a failing message are counted in our own header, because since RabbitMQ 4.3 a requeue by <c>basic.nack</c> no longer raises
/// the broker's delivery count.
/// </summary>
public static class RabbitMqTopology
{
    public const string Exchange = "documind.events";
    public const string DeadLetterExchange = "documind.events.dlx";

    public const string IngestionQueue = "documind.ingestion";
    public const string StatusQueue = "documind.api.status";

    public const int MaxDeliveryAttempts = 3;

    public const string CorrelationHeader = "correlation-id";
    public const string AttemptHeader = "x-attempt";

    private static readonly (string Queue, string[] RoutingKeys)[] Queues =
    [
        (IngestionQueue, [IngestionRouting.Uploaded, IngestionRouting.Deleted]),
        (StatusQueue, [IngestionRouting.Ingested, IngestionRouting.Failed]),
    ];

    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: cancellationToken);

        foreach (var (queue, routingKeys) in Queues)
        {
            await channel.QueueDeclareAsync(
                queue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-queue-type"] = "quorum",
                    ["x-dead-letter-exchange"] = DeadLetterExchange,
                    ["x-dead-letter-routing-key"] = queue,
                    ["x-delivery-limit"] = MaxDeliveryAttempts,
                },
                cancellationToken: cancellationToken);
            foreach (var routingKey in routingKeys)
            {
                await channel.QueueBindAsync(queue, Exchange, routingKey, cancellationToken: cancellationToken);
            }

            await channel.QueueDeclareAsync(
                $"{queue}.dlq",
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" },
                cancellationToken: cancellationToken);
            await channel.QueueBindAsync($"{queue}.dlq", DeadLetterExchange, queue, cancellationToken: cancellationToken);
        }
    }
}
