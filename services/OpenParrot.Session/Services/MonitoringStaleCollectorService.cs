namespace OpenParrot.Session.Services;

public sealed class MonitoringStaleCollectorService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<MonitoringStaleCollectorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ComputeMonitoringService>().CheckCollectorStalenessAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Could not evaluate monitoring collector freshness."); }
            await Task.Delay(TimeSpan.FromMinutes(1), timeProvider, stoppingToken);
        }
    }
}
