using OpenParrot.Shared.Attachments;

namespace OpenParrot.Connect.Services;

public sealed class AttachmentRetentionCleanupService(
    IConfiguration config,
    AttachmentRetentionPruner pruner,
    ILogger<AttachmentRetentionCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var days = Math.Max(1, config.GetValue("OpenParrot:Retention:AttachmentDays", 30));
                await pruner.DeleteExpiredUnreferencedFilesAsync(DateTimeOffset.UtcNow.AddDays(-days), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Connect attachment retention cleanup failed.");
            }

            var seconds = Math.Max(60, config.GetValue("OpenParrot:Retention:CleanupIntervalSeconds", 3600));
            await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
        }
    }
}
