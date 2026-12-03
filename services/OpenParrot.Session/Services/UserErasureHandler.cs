using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Attachments;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed class UserErasureHandler(SessionDbContext db, IConfiguration? configuration = null)
{
    public async Task<UserErasureDispatchResponse> EraseAsync(UserErasureDispatchRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.JobId) || string.IsNullOrWhiteSpace(request.UserId)
            || string.IsNullOrWhiteSpace(request.Pseudonym) || request.BatchSize <= 0)
            throw new ArgumentException("Invalid erasure request.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), request.UserId, ct);
        foreach (var key in request.OwnedAgentIds.Select(id => $"AgentId:{id}").Concat(request.OwnedJobs.Select(job => UserErasureFence.JobKey(job.AgentId, job.JobId))).Order(StringComparer.Ordinal))
            await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), key, ct);
        var ownedRuns = await db.Runs.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).Select(x => x.RunId).ToListAsync(ct);
        var ownedChats = await db.ChatSessions.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).Select(x => x.ChatSessionId).ToListAsync(ct);
        foreach (var key in ownedRuns.Select(id => $"RunId:{id}").Concat(ownedChats.Select(id => $"ChatSessionId:{id}")).Order(StringComparer.Ordinal))
            await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), key, ct);
        if (request.CollectAttachmentsOnly)
        {
            var json = await db.Messages.Where(x => (x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)) && x.AttachmentsJson != null)
                .Select(x => x.AttachmentsJson).ToListAsync(ct);
            var root = AttachmentStorageLocator.ResolveRootPath(configuration ?? throw new InvalidOperationException("Attachment storage must be configured."));
            var keys = json.SelectMany(x => AttachmentReferenceCodec.ExtractStorageKeys(x, root)).Distinct().ToArray();
            await transaction.CommitAsync(ct);
            return new UserErasureDispatchResponse(true) { StorageKeys = keys };
        }
        var runIds = db.Runs.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id)
            .Take(request.BatchSize).Select(x => x.RunId);
        await db.RunSteps.Where(x => runIds.Contains(x.RunId)).ExecuteDeleteAsync(ct);
        await db.Messages.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Runs.Where(x => runIds.Contains(x.RunId)).ExecuteDeleteAsync(ct);
        await db.RunStatistics.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.RunId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.TaskStatistics.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.TaskId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Tasks.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.PendingQuestions.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.UserNotifications.Where(x => x.UserId == request.UserId).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.SessionHistoryMetrics.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.SessionContextCheckpoints.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.SessionHistoryCompressionOperations.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.ChatNavigationGroups.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.ChatSessions.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId)).OrderBy(x => x.Id).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.UserUsageLimits.Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.MonitoringAlertAcknowledgements.Where(x => x.UserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);

        await db.UsageRecords.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserId, (string?)null)
                .SetProperty(x => x.AgentId, UserErasureFence.Anonymous).SetProperty(x => x.RunId, UserErasureFence.Anonymous)
                .SetProperty(x => x.ChatSessionId, (string?)null).SetProperty(x => x.StepId, (string?)null)
                .SetProperty(x => x.JobId, (string?)null).SetProperty(x => x.CorrelationId, (string?)null), ct);
        await db.AuditEvents.Where(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId!) || x.Details.Contains(request.UserId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserId, (string?)null)
                .SetProperty(x => x.AgentId, (string?)null).SetProperty(x => x.Details, UserErasureFence.RedactedDetails), ct);
        await transaction.CommitAsync(ct);

        var remaining = await db.ChatNavigationGroups.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.ChatSessions.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.Messages.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.Runs.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.RunStatistics.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.TaskStatistics.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.Tasks.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.PendingQuestions.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.UserNotifications.AnyAsync(x => x.UserId == request.UserId, ct)
            || await db.SessionHistoryMetrics.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.SessionContextCheckpoints.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.SessionHistoryCompressionOperations.AnyAsync(x => x.UserId == request.UserId || request.OwnedAgentIds.Contains(x.AgentId), ct)
            || await db.MonitoringAlertAcknowledgements.AnyAsync(x => x.UserId == request.UserId, ct);
        return new UserErasureDispatchResponse(!remaining);
    }
}
