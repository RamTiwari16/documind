using System.Text;
using DocuMind.Application.Documents;
using RabbitMQ.Client;

namespace DocuMind.Infrastructure.Messaging;

/// <summary>
/// Publishes persistent JSON to <c>documind.events</c> and returns only when the broker has confirmed the message. A message
/// that matches no queue is returned by the broker (<c>mandatory</c>) and reported as a failure, so the outbox keeps it instead
/// of losing it. One channel, used one message at a time; a failure drops the channel so the next call makes a fresh one.
/// </summary>
public sealed class RabbitMqPublisher(RabbitMqConnection connection) : IMessagePublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public Task PublishAsync(string routingKey, string payloadJson, string? correlationId, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(correlationId))
        {
            headers[RabbitMqTopology.CorrelationHeader] = correlationId;
        }

        return PublishAsync(routingKey, Encoding.UTF8.GetBytes(payloadJson), headers, cancellationToken);
    }

    /// <summary>Puts a message back on the exchange (a retry): the same body and routing key with the headers given.</summary>
    public async Task PublishAsync(
        string routingKey, ReadOnlyMemory<byte> body, IDictionary<string, object?> headers, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var channel = await ChannelAsync(cancellationToken);
            var properties = new BasicProperties
            {
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                Headers = headers,
            };

            try
            {
                await channel.BasicPublishAsync(RabbitMqTopology.Exchange, routingKey, mandatory: true, properties, body, cancellationToken);
            }
            catch
            {
                await DropChannelAsync();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DropChannelAsync();
        _gate.Dispose();
    }

    private async Task<IChannel> ChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        await DropChannelAsync();
        var broker = await connection.GetAsync(cancellationToken);
        var channel = await broker.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);
        await RabbitMqTopology.DeclareAsync(channel, cancellationToken);
        _channel = channel;
        return channel;
    }

    private async Task DropChannelAsync()
    {
        if (_channel is null)
        {
            return;
        }

        var channel = _channel;
        _channel = null;
        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // a channel that is already broken cannot be closed any further
        }
    }
}

/// <summary>Registered when <c>RabbitMq:Enabled</c> is false: publishing fails loudly, so the outbox keeps its messages.</summary>
internal sealed class DisabledMessagePublisher : IMessagePublisher
{
    public Task PublishAsync(string routingKey, string payloadJson, string? correlationId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("RabbitMQ is disabled (RabbitMq:Enabled is false).");
}
