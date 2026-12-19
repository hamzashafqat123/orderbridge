using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OrderBridge.Core.Ports;

namespace OrderBridge.Infrastructure.Queue;

/// <summary>
/// Default in-process queue. Messages are not durable here, but nothing is lost on a crash:
/// the outbox row stays "dispatched but not processed" and is re-dispatched on startup.
/// </summary>
public sealed class InMemoryMessageQueue : IMessageQueue
{
    private readonly Channel<SyncMessage> _channel = Channel.CreateBounded<SyncMessage>(
        new BoundedChannelOptions(1_000) { FullMode = BoundedChannelFullMode.Wait });

    public ValueTask PublishAsync(SyncMessage message, CancellationToken cancellationToken) =>
        _channel.Writer.WriteAsync(message, cancellationToken);

    public async IAsyncEnumerable<SyncMessage> ConsumeAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var message in _channel.Reader.ReadAllAsync(cancellationToken))
            yield return message;
    }
}
