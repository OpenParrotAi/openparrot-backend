using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Attachments;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

public sealed class UserErasureHandler(RouteDbContext db, IConfiguration? configuration = null, IWorkflowArtifactStore? artifacts = null)
{
    public async Task<UserErasureDispatchResponse> EraseAsync(UserErasureDispatchRequest request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), request.UserId, ct);
        foreach (var key in request.OwnedAgentIds.Select(id => $"AgentId:{id}").Concat(request.OwnedJobs.Select(job => UserErasureFence.JobKey(job.AgentId, job.JobId))).Order(StringComparer.Ordinal))
            await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), key, ct);
        // Claimed work must drain before its file references or output trees are removed.
        if (await db.QueueItems.AnyAsync(x => (x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)) && x.ProcessGeneration != null && !x.ExecutionCompleted, ct))
        {
            await transaction.CommitAsync(ct);
            return new UserErasureDispatchResponse(false);
        }
        var ownedPlans = await db.DelegationPlans.Where(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId)).Select(x => x.PlanId).ToListAsync(ct);
        var ownedTemplates = await db.DelegationPlanTemplates.Where(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId)).Select(x => x.TemplateId).ToListAsync(ct);
        foreach (var key in ownedPlans.Select(id => $"PlanId:{id}").Concat(ownedTemplates.Select(id => $"TemplateId:{id}")).Order(StringComparer.Ordinal))
            await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), key, ct);
        if (request.CollectAttachmentsOnly)
        {
            var queued = await db.QueueItems.Where(x => (x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)) && x.AttachmentsJson != null).Select(x => x.AttachmentsJson).ToListAsync(ct);
            var dead = await db.DeadLetters.Where(x => (x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)) && x.AttachmentsJson != null).Select(x => x.AttachmentsJson).ToListAsync(ct);
            var root = AttachmentStorageLocator.ResolveRootPath(configuration ?? throw new InvalidOperationException("Attachment storage must be configured."));
            var keys = queued.Concat(dead).SelectMany(x => AttachmentReferenceCodec.ExtractStorageKeys(x, root)).Distinct().ToArray();
            await transaction.CommitAsync(ct);
            return new UserErasureDispatchResponse(true) { StorageKeys = keys };
        }
        if (artifacts is not null)
            foreach (var planId in await db.DelegationPlans.Where(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId))
                .OrderBy(x => x.Id).Take(request.BatchSize).Select(x => x.PlanId).ToListAsync(ct))
                await artifacts.ErasePlanAsync(planId, ct);
        var queueIds = await db.QueueItems.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).Select(x => x.Id.ToString()).ToListAsync(ct);
        await db.RouteIdempotencyRecords.Where(x => x.UserId == request.UserId || queueIds.Contains(x.RequestId)
            || request.OwnedAgentIds.Contains(x.AgentId)).ExecuteDeleteAsync(ct);
        await db.ScheduledJobStates.Where(UserErasureFence.MatchesOwnedJobs<ScheduledJobStateEntity>(request.OwnedJobs)).ExecuteDeleteAsync(ct);
        var planIds = db.DelegationPlans.Where(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId)).OrderBy(x => x.Id)
            .Take(request.BatchSize).Select(x => x.PlanId);
        await db.WorkflowResultShares.Where(x => planIds.Contains(x.PlanId) || x.GranteeUserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.WorkflowResultPublications.Where(x => planIds.Contains(x.PlanId) || x.OwnerUserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.DelegationNodes.Where(x => planIds.Contains(x.PlanId)).ExecuteDeleteAsync(ct);
        await db.DelegationPlans.Where(x => planIds.Contains(x.PlanId)).ExecuteDeleteAsync(ct);

        var templateIds = db.DelegationPlanTemplates.Where(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId)).OrderBy(x => x.Id)
            .Take(request.BatchSize).Select(x => x.TemplateId);
        await db.DelegationPlanTemplateShares.Where(x => templateIds.Contains(x.TemplateId) || x.GranteeUserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.DelegationPlanTemplates.Where(x => templateIds.Contains(x.TemplateId)).ExecuteDeleteAsync(ct);
        await db.ChatActivities.Where(x => db.QueueItems.Any(q => q.Id == x.QueueItemId && (q.UserId == request.UserId || request.OwnedAgentIds.Contains(q.AgentId)))).ExecuteDeleteAsync(ct);
        await db.QueueItems.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.DeadLetters.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.ScopeGates.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.StandaloneDelegations.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Set<OpenParrot.Route.Data.ProjectRunEntity>().Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.Set<OpenParrot.Route.Data.ProjectRetrievalEntity>().Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.SecurityAuditOutbox.Where(x => x.UserId == request.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserId, (string?)null)
                .SetProperty(x => x.Details, UserErasureFence.RedactedDetails), ct);
        await RouteSecurityAuditOutbox.AddErasureIfMissingAsync(db, request, DateTimeOffset.UtcNow, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var remaining = await db.DelegationPlans.AnyAsync(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId), ct)
            || await db.DelegationPlanTemplates.AnyAsync(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId), ct)
            || await db.WorkflowResultPublications.AnyAsync(x => x.OwnerUserId == request.UserId, ct)
            || await db.WorkflowResultShares.AnyAsync(x => x.GranteeUserId == request.UserId, ct)
            || await db.DelegationPlanTemplateShares.AnyAsync(x => x.GranteeUserId == request.UserId, ct)
            || await db.QueueItems.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.DeadLetters.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.ScopeGates.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.StandaloneDelegations.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId), ct);
        return new UserErasureDispatchResponse(!remaining);
    }
}
