namespace OpenParrot.Session.Services;

public sealed class MonitoringRetentionCleanupService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<MonitoringRetentionCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunOnceAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, 2, 0, 0, TimeSpan.Zero);
            if (next <= now) next = next.AddDays(1);
            try { await Task.Delay(next - now, timeProvider, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            await RunOnceAsync(stoppingToken);
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var deleted = await scope.ServiceProvider.GetRequiredService<ComputeMonitoringService>().CleanupAsync(cancellationToken);
            if (deleted > 0) logger.LogInformation("Monitoring retention cleanup deleted {DeletedCount} expired records.", deleted);
            return deleted;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Monitoring retention cleanup failed.");
            return 0;
        }
    }
}
