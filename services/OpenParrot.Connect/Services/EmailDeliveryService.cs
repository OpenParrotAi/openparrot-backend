using System.Threading.Channels;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

public sealed record QueuedEmailDelivery(string DeliveryId, EmailOutboundMessage Message, DateTimeOffset QueuedAt);

public sealed class EmailDeliveryQueue(IConfiguration? configuration = null) : IDisposable
{
    private readonly BoundedDeliveryQueue<QueuedEmailDelivery> _channel = new("email", configuration);

    public void Dispose() => _channel.Dispose();

    public ValueTask QueueAsync(QueuedEmailDelivery item, CancellationToken cancellationToken)
        => _channel.QueueAsync(item, cancellationToken);

    public IAsyncEnumerable<QueuedEmailDelivery> ReadAllAsync(CancellationToken cancellationToken)
        => _channel.ReadAllAsync(cancellationToken);
}

public sealed class EmailDeliveryService(
    EmailDeliveryQueue deliveryQueue,
    EgressChannelClient egress,
    ILogger<EmailDeliveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Email delivery service started.");

        await foreach (var delivery in deliveryQueue.ReadAllAsync(stoppingToken))
        {
            try
            {
                var result = await egress.SendEmailAsync(delivery.Message, stoppingToken);
                DeliveryMetrics.Record("email", result.Success);
                if (!result.Success)
                {
                    logger.LogWarning("Email delivery {DeliveryId} failed with {FailureCode}.", delivery.DeliveryId, result.ErrorCode);
                    continue;
                }
                logger.LogInformation("Delivered email for agent {AgentId} via {AccountId}.", delivery.Message.AgentId, delivery.Message.AccountId);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                DeliveryMetrics.Record("email", false);
                logger.LogWarning("Email delivery {DeliveryId} failed with {ExceptionType}.", delivery.DeliveryId, ex.GetType().Name);
            }
        }
    }

}
