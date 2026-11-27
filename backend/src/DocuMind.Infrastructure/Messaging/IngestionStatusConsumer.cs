using DocuMind.Application.Documents;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace DocuMind.Infrastructure.Messaging;

/// <summary>
/// Receives <c>document.ingested</c> and <c>document.failed</c> from the worker and applies them (ADR-007). One message at a
/// time. All judgement lives in <see cref="StatusEventProcessor"/>; this class moves messages and applies its decision:
/// acknowledge, dead-letter (reject without requeue), or retry, which republishes the message with <c>x-attempt</c> one higher
/// and only then acknowledges the original (at least once; applying a result twice is harmless).
/// If the connection drops it reconnects, with a pause so a missing broker does not spin.
/// </summary>
public sealed partial class IngestionStatusConsumer(
    RabbitMqConnection connection,
    RabbitMqPublisher publisher,
    IServiceScopeFactory scopes,
    IOptions<RabbitMqOptions> options,
    DatabaseReadiness readiness,
    ILogger<IngestionStatusConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryBase = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryCap = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return; // no broker configured: nothing to consume
        }

        // A status message is applied to the database, so no consuming before the start-up migrations are done.
        if (!await readiness.WaitUntilReadyAsync(stoppingToken))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeUntilDisconnectedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogConsumerFailed(logger, exception.GetType().Name);
            }

            try
            {
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ConsumeUntilDisconnectedAsync(CancellationToken stoppingToken)
    {
        var broker = await connection.GetAsync(stoppingToken);
        await using var channel = await broker.CreateChannelAsync(cancellationToken: stoppingToken);
        await RabbitMqTopology.DeclareAsync(channel, stoppingToken);
        await channel.BasicQosAsync(0, 1, global: false, stoppingToken);

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, _) =>
        {
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(channel, delivery, stoppingToken);
        await channel.BasicConsumeAsync(RabbitMqTopology.StatusQueue, autoAck: false, consumer, stoppingToken);
        LogConsuming(logger);

        await using var registration = stoppingToken.Register(() => disconnected.TrySetResult());
        await disconnected.Task;
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken stoppingToken)
    {
        try
        {
            var attempt = RabbitMqHeaders.Attempt(delivery.BasicProperties.Headers);
            StatusOutcome outcome;
            using (var scope = scopes.CreateScope())
            {
                var processor = new StatusEventProcessor(
                    scope.ServiceProvider.GetRequiredService<IIngestionResultService>(),
                    RabbitMqTopology.MaxDeliveryAttempts,
                    RetryBase,
                    RetryCap);
                outcome = await processor.ProcessAsync(delivery.RoutingKey, delivery.Body, attempt, stoppingToken);
            }

            switch (outcome.Settlement)
            {
                case StatusSettlement.Ack:
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);
                    break;
                case StatusSettlement.DeadLetter:
                    LogDeadLettered(logger, delivery.RoutingKey);
                    await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, stoppingToken);
                    break;
                default:
                    await Task.Delay(outcome.Delay, stoppingToken);
                    await RepublishAsync(delivery, attempt + 1, stoppingToken);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);
                    break;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down: the unacknowledged message goes back to the queue when the channel closes
        }
        catch (Exception exception)
        {
            LogHandlingFailed(logger, exception.GetType().Name);
            await RejectQuietlyAsync(channel, delivery.DeliveryTag);
        }
    }

    private Task RepublishAsync(BasicDeliverEventArgs delivery, int attempt, CancellationToken stoppingToken)
    {
        var headers = new Dictionary<string, object?>(delivery.BasicProperties.Headers ?? new Dictionary<string, object?>())
        {
            [RabbitMqTopology.AttemptHeader] = attempt,
        };
        return publisher.PublishAsync(delivery.RoutingKey, delivery.Body, headers, stoppingToken);
    }

    private static async Task RejectQuietlyAsync(IChannel channel, ulong deliveryTag)
    {
        try
        {
            await channel.BasicRejectAsync(deliveryTag, requeue: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // the channel is gone; the broker returns the message to the queue
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Consuming document status events.")]
    private static partial void LogConsuming(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The status consumer lost its broker connection ({Reason}); reconnecting.")]
    private static partial void LogConsumerFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "A status event ({RoutingKey}) could not be processed and was dead-lettered.")]
    private static partial void LogDeadLettered(ILogger logger, string routingKey);

    [LoggerMessage(Level = LogLevel.Error, Message = "Handling a status event failed unexpectedly ({Reason}); it was dead-lettered.")]
    private static partial void LogHandlingFailed(ILogger logger, string reason);
}
