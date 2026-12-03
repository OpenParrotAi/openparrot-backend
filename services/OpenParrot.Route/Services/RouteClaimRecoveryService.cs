using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

/// <summary>Reconciles abandoned claims. Never submits an interrupted request for execution.</summary>
public sealed class RouteClaimRecoveryService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration config, RouteExecutionContext execution, ILogger<RouteClaimRecoveryService> logger) : BackgroundService
{
    public const string InterruptedReason = "Route process interrupted. Side effects may have occurred; manual review is required before replay.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(10));
                await RecoverOneAsync(budget.Token);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Route claim reconciliation remains pending; interrupted work will not be replayed.");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task<bool> RecoverOneAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var pendingIds = execution.GetPendingReconciliationIds();
        var item = (await db.QueueItems.FromSqlInterpolated($"""
            SELECT * FROM "RouteQueueItems" WHERE "ProcessGeneration" IS NOT NULL
            AND ("ProcessGeneration" <> {execution.ProcessGeneration} OR "Id" = ANY({pendingIds}))
            ORDER BY "Id" FOR UPDATE SKIP LOCKED LIMIT 1
            """).ToListAsync(ct)).FirstOrDefault();
        if (item is null)
        {
            // Includes markers left by the pre-claim implementation. Single-host upgrade requires stopping the previous process.
            await db.ChatActivities.Where(x => !db.QueueItems.Any(q => q.Id == x.QueueItemId)).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            if (pendingIds.Length > 0)
            {
                var retainedIds = await db.QueueItems.Where(x => pendingIds.Contains(x.Id)).Select(x => x.Id).ToArrayAsync(ct);
                foreach (var id in pendingIds.Except(retainedIds)) execution.ReconciliationCompleted(id);
            }
            return false;
        }

        var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var session = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
        var completed = item.ExecutionCompleted;
        item.RunId ??= $"route-interrupted-{item.Id}";
        if (item.RunId is not null)
        {
            using var response = await client.GetAsync($"{session}/api/runs/{Uri.EscapeDataString(item.RunId)}", ct);
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                var run = await response.Content.ReadFromJsonAsync<Run>(RouteJsonOptions.CreateRouteJsonOptions(), ct) ?? throw new InvalidOperationException("Session returned no run state.");
                completed |= run.Status is RunStatus.Completed or RunStatus.WaitingForInput or RunStatus.WaitingForTool;
                if (!completed && run.Status == RunStatus.Running)
                {
                    using var update = await client.PutAsJsonAsync($"{session}/api/runs/{Uri.EscapeDataString(item.RunId)}",
                        new RunUpdate(RunStatus.Failed, CompletedAt: DateTimeOffset.UtcNow, FailureReason: InterruptedReason), ct);
                    update.EnsureSuccessStatusCode();
                }
            }
            else if (!completed)
            {
                using var created = await client.PostAsJsonAsync($"{session}/api/runs", new Run(item.RunId, item.AgentId,
                    item.UserId, (ChannelKind)item.Channel, RunStatus.Failed, item.RequestedAt, StartedAt: item.ClaimedAt,
                    CompletedAt: DateTimeOffset.UtcNow, FailureReason: InterruptedReason, CorrelationId: item.CorrelationId,
                    JobId: item.JobId, ChatSessionId: item.ChatSessionId), ct);
                created.EnsureSuccessStatusCode();
            }
        }

        if (!completed)
        {
            if (!string.IsNullOrWhiteSpace(item.CorrelationId))
            {
                using var failed = await client.PostAsJsonAsync($"{session}/api/tasks/by-correlation/{Uri.EscapeDataString(item.CorrelationId)}/fail",
                    new AgentTaskFailureRequest(InterruptedReason), ct);
                if (failed.StatusCode != HttpStatusCode.NotFound) failed.EnsureSuccessStatusCode();
            }
            if (item.WorkflowPlanId is not null && item.WorkflowNodeId is not null)
            {
                await db.DelegationNodes.Where(x => x.PlanId == item.WorkflowPlanId && x.NodeId == item.WorkflowNodeId
                    && (x.Status == "Queued" || x.Status == "Running" || x.Status == "Blocked"))
                    .ExecuteUpdateAsync(x => x.SetProperty(n => n.Status, "Failed")
                        .SetProperty(n => n.CompletedAt, DateTimeOffset.UtcNow).SetProperty(n => n.FailureReason, InterruptedReason), ct);
                await db.DelegationPlans.Where(x => x.PlanId == item.WorkflowPlanId && x.Status != "Completed" && x.Status != "Cancelled")
                    .ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, "Failed").SetProperty(p => p.CompletedAt, DateTimeOffset.UtcNow), ct);
            }
            var coordinator = scope.ServiceProvider.GetService<IStandaloneDelegationCoordinator>();
            if (coordinator is not null) await coordinator.RecordTerminalFailureAsync(item.CorrelationId, InterruptedReason, ct);

            // Copy only submission fields. Recovery itself is never a runnable queue entry.
            var dead = new DeadLetterItem
            {
                ClaimedQueueItemId = item.Id,
                AgentId = item.AgentId,
                UserId = item.UserId,
                JobId = item.JobId,
                CorrelationId = item.CorrelationId,
                WorkflowPlanId = item.WorkflowPlanId,
                WorkflowNodeId = item.WorkflowNodeId,
                WorkflowArtifactPlanId = item.WorkflowArtifactPlanId,
                WorkflowArtifactNodeId = item.WorkflowArtifactNodeId,
                DelegationOwnerAgentId = item.DelegationOwnerAgentId,
                Message = item.Message,
                AttachmentsJson = item.AttachmentsJson,
                Channel = item.Channel,
                SuppressUserVisibleOutput = item.SuppressUserVisibleOutput,
                PersistRequestMessageToSession = item.PersistRequestMessageToSession,
                LoadConversationHistory = item.LoadConversationHistory,
                Purpose = item.Purpose,
                ChatSessionId = item.ChatSessionId, ProjectParentRunId = item.ProjectParentRunId,
                HistoryCompressionOperationId = item.HistoryCompressionOperationId,
                AttemptCount = item.AttemptCount,
                RequestedAt = item.RequestedAt,
                LastError = InterruptedReason,
                FailedAt = DateTimeOffset.UtcNow
            };
            if (!await db.DeadLetters.AnyAsync(x => x.ClaimedQueueItemId == item.Id, ct)) db.DeadLetters.Add(dead);
        }
        if (item.HistoryCompressionOperationId is not null)
        {
            var processor = scope.ServiceProvider.GetService<HistoryCompressionProcessor>();
            if (!completed && processor is not null)
                await processor.MarkFailedAsync(ToRequest(item), "route_process_interrupted", InterruptedReason, false, ct);
            await db.ScopeGates.Where(x => x.CompressionOperationId == item.HistoryCompressionOperationId).ExecuteDeleteAsync(ct);
        }
        await db.ChatActivities.Where(x => x.QueueItemId == item.Id).ExecuteDeleteAsync(ct);
        db.QueueItems.Remove(item);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        execution.ReconciliationCompleted(item.Id);
        logger.LogWarning("Reconciled Route claim {QueueItemId}, run {RunId}, preserved outcome {Completed}. No automatic replay.", item.Id, item.RunId, completed);
        return true;
    }

    private static AgentRequest ToRequest(RouteQueueItem item) => new(item.AgentId, item.UserId, item.Message,
        (ChannelKind)item.Channel, item.RequestedAt, JobId: item.JobId, CorrelationId: item.CorrelationId,
        Purpose: (AgentRequestPurpose)item.Purpose, ChatSessionId: item.ChatSessionId, ProjectParentRunId: item.ProjectParentRunId,
        HistoryCompressionOperationId: item.HistoryCompressionOperationId);
}
