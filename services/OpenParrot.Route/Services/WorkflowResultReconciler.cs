namespace OpenParrot.Route.Services;

/// <summary>Backfills terminal plans and retries interrupted result publications after restart.</summary>
public sealed class WorkflowResultReconciler(IWorkflowResultStore results, ILogger<WorkflowResultReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await results.PublishTerminalPlansAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Workflow result reconciliation failed."); }
            try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
