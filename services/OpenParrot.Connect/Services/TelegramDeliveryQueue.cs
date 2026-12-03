using System.Threading.Channels;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

public sealed record QueuedTelegramDelivery(
    string DeliveryId,
    TelegramOutboundMessage Message,
    DateTimeOffset EnqueuedAt
);

public sealed class TelegramDeliveryQueue(IConfiguration? configuration = null) : IDisposable
{
    private readonly BoundedDeliveryQueue<QueuedTelegramDelivery> _channel = new("telegram", configuration);

    public void Dispose() => _channel.Dispose();

    public ValueTask QueueAsync(QueuedTelegramDelivery delivery, CancellationToken cancellationToken)
    {
        return _channel.QueueAsync(delivery, cancellationToken);
    }

    public IAsyncEnumerable<QueuedTelegramDelivery> ReadAllAsync(CancellationToken cancellationToken)
    {
        return _channel.ReadAllAsync(cancellationToken);
    }
}
