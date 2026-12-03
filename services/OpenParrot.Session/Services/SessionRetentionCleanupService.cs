using Microsoft.Extensions.DependencyInjection;

namespace OpenParrot.Session.Services;

public sealed class SessionRetentionCleanupService(
    IServiceScopeFactory scopeFactory,
    SessionPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<SessionRetentionCleanupService> logger) : BackgroundService
{
    public async Task<SessionRetentionCleanupResult> RunCleanupOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<SessionStore>();
        var now = timeProvider.GetUtcNow();
        var result = await store.CleanupExpiredHistoryAsync(new SessionRetentionCutoffs(
            now.AddDays(-policy.TerminalContentDays),
            now.AddDays(-policy.ResolvedStateDays),
            now.AddDays(-policy.AuditDays),
            now.AddDays(-policy.UsageDays),
            policy.CleanupBatchSize), cancellationToken);
        result = result with
        {
            DeletedAttachmentFileCount = 0
        };

        if (result.DeletedMessageCount > 0
            || result.DeletedAuditEventCount > 0
            || result.DeletedRunCount > 0
            || result.DeletedRunStepCount > 0
            || result.DeletedAttachmentFileCount > 0)
        {
            logger.LogInformation(
                "Session retention cleanup deleted {DeletedMessageCount} messages, {DeletedAuditEventCount} audit events, {DeletedRunCount} runs, {DeletedRunStepCount} run steps, and {DeletedAttachmentFileCount} attachment files older than {Cutoff}.",
                result.DeletedMessageCount,
                result.DeletedAuditEventCount,
                result.DeletedRunCount,
                result.DeletedRunStepCount,
                result.DeletedAttachmentFileCount,
                result.Cutoff);
        }

        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cleanupInterval = TimeSpan.FromSeconds(policy.CleanupIntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCleanupOnceAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Session retention cleanup failed.");
            }

            try
            {
                await Task.Delay(cleanupInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
