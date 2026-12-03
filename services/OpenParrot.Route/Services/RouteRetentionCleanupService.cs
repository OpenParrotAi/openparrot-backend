using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

public sealed class RouteRetentionCleanupService(
    IServiceScopeFactory scopeFactory,
    IConfiguration config,
    ILogger<RouteRetentionCleanupService> logger) : BackgroundService
{
    public async Task<RouteRetentionCleanupResult> RunCleanupOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var artifactStore = scope.ServiceProvider.GetRequiredService<IWorkflowArtifactStore>();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-ResolveRetentionDays());
        var result = await queue.CleanupExpiredDeadLettersAsync(cutoff, cancellationToken);
        var planRetentionRows = await db.DelegationPlans
            .AsNoTracking()
            .Select(plan => new { plan.PlanId, plan.Status, plan.CompletedAt })
            .ToListAsync(cancellationToken);
        var activePlanIds = planRetentionRows
            .Where(plan => !IsTerminalPlanStatus(plan.Status))
            .Select(plan => plan.PlanId)
            .ToArray();
        var expiredTerminalPlanIds = planRetentionRows
            .Where(plan => IsTerminalPlanStatus(plan.Status)
                && plan.CompletedAt is not null
                && plan.CompletedAt < cutoff)
            .Select(plan => plan.PlanId)
            .ToArray();
        // Restrict the database query to delivered terminal rows, then apply the cutoff in memory
        // before removing the matching entities.
        var deliveredStandaloneDelegations = await db.StandaloneDelegations
            .Where(delegation => delegation.DeliveredAt != null
                && (delegation.DeliveryState == nameof(StandaloneDelegationDeliveryState.InlineConsumed)
                    || delegation.DeliveryState == nameof(StandaloneDelegationDeliveryState.ResumeQueued)
                    || delegation.DeliveryState == nameof(StandaloneDelegationDeliveryState.Cancelled)))
            .ToListAsync(cancellationToken);
        var expiredStandaloneDelegations = deliveredStandaloneDelegations
            .Where(delegation => delegation.DeliveredAt < cutoff)
            .ToArray();
        if (expiredStandaloneDelegations.Length > 0)
        {
            db.StandaloneDelegations.RemoveRange(expiredStandaloneDelegations);
            await db.SaveChangesAsync(cancellationToken);
        }
        result = result with
        {
            DeletedAttachmentFileCount = 0,
            DeletedWorkflowRunArtifactDirectoryCount = await artifactStore.DeleteExpiredRunDirectoriesAsync(
                cutoff,
                activePlanIds,
                expiredTerminalPlanIds,
                cancellationToken)
        };

        if (result.DeletedDeadLetterCount > 0
            || result.DeletedAttachmentFileCount > 0
            || result.DeletedWorkflowRunArtifactDirectoryCount > 0)
        {
            logger.LogInformation(
                "Route retention cleanup deleted {DeletedDeadLetterCount} dead letters, {DeletedAttachmentFileCount} attachment files, and {DeletedWorkflowRunArtifactDirectoryCount} workflow artifact directories older than {Cutoff}.",
                result.DeletedDeadLetterCount,
                result.DeletedAttachmentFileCount,
                result.DeletedWorkflowRunArtifactDirectoryCount,
                result.Cutoff);
        }

        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled())
        {
            return;
        }

        var cleanupInterval = ResolveCleanupInterval();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCleanupOnceAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Route retention cleanup failed.");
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

    private bool IsEnabled()
    {
        var configured = config["OpenParrot:Retention:Enabled"];
        return !bool.TryParse(configured, out var enabled) || enabled;
    }

    private int ResolveRetentionDays()
    {
        var configured = config["OpenParrot:Retention:RetentionDays"];
        return int.TryParse(configured, out var retentionDays) && retentionDays > 0
            ? retentionDays
            : 7;
    }

    private static bool IsTerminalPlanStatus(string status)
        => string.Equals(status, DelegationPlanStatus.Completed.ToString(), StringComparison.Ordinal)
            || string.Equals(status, DelegationPlanStatus.Failed.ToString(), StringComparison.Ordinal)
            || string.Equals(status, DelegationPlanStatus.Cancelled.ToString(), StringComparison.Ordinal);

    private TimeSpan ResolveCleanupInterval()
    {
        var configured = config["OpenParrot:Retention:CleanupIntervalSeconds"];
        return int.TryParse(configured, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromHours(1);
    }
}
