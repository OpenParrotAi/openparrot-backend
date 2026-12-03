using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services;

public sealed class UserErasureHandler(SettingsDbContext db)
{
    public async Task<UserErasureDispatchResponse> EraseAsync(UserErasureDispatchRequest request, CancellationToken ct)
    {
        var userIdHash = SettingsUserLifecycleFence.HashUserId(request.UserId);
        await SettingsUserLifecycleFence.EnsureSchemaAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await SettingsUserLifecycleFence.AcquireAsync(db, userIdHash, ct);
        var ownedAgents = await db.Agents.Where(x => x.OwnerUserId == request.UserId).Select(x => x.AgentId).ToListAsync(ct);
        var ownedJobs = await db.Jobs.Where(x => x.CreatorUserId == request.UserId || ownedAgents.Contains(x.AgentId)).Select(x => new UserErasureOwnedJob(x.AgentId, x.JobId)).ToListAsync(ct);
        var ownedProjects = await db.Set<ProjectEntity>().Where(x => x.UserId == request.UserId).Select(x => x.ProjectId).ToListAsync(ct);
        foreach (var key in ownedAgents.Select(id => $"AgentId:{id}").Concat(ownedJobs.Select(job => UserErasureFence.JobKey(job.AgentId, job.JobId))).Concat(ownedProjects.Select(id => $"ProjectId:{id}")).Order(StringComparer.Ordinal))
            await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), key, ct);

        if (!await db.UserErasureTombstones.AnyAsync(x => x.UserIdHash == userIdHash, ct))
        {
            db.UserErasureTombstones.Add(new SettingsUserErasureTombstoneEntity
            {
                UserIdHash = userIdHash,
                ErasedAt = DateTimeOffset.UtcNow
            });
        }

        if (request.CollectAttachmentsOnly)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new UserErasureDispatchResponse(true) { OwnedAgentIds = ownedAgents, OwnedJobs = ownedJobs };
        }

        await db.UserLocalizations.Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.UserAgentAssignments.Where(x => x.UserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Set<ProjectEntity>().Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.UserAgentMemoryDocuments.Where(x => x.UserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.UserVaultProfiles.Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
        await db.UserWorkspaceProfiles.Where(x => x.UserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.TelegramChannelAllowedUsers.Where(x => x.UserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Jobs.Where(x => x.CreatorUserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Jobs.Where(UserErasureFence.MatchesOwnedJobs<JobEntity>(request.OwnedJobs)).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Skills.Where(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId!)).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.EmailAccounts.Where(x => x.OwnerUserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.Agents.Where(x => x.OwnerUserId == request.UserId).Take(request.BatchSize).ExecuteDeleteAsync(ct);
        await db.SecurityAuditOutbox.Where(x => x.UserId == request.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserId, (string?)null)
                .SetProperty(x => x.Details, UserErasureFence.RedactedDetails), ct);
        await SettingsSecurityAuditOutbox.AddErasureIfMissingAsync(db, request, DateTimeOffset.UtcNow, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var remaining = await db.UserAgentAssignments.AnyAsync(x => x.UserId == request.UserId, ct)
            || await db.UserAgentMemoryDocuments.AnyAsync(x => x.UserId == request.UserId, ct)
            || await db.UserVaultProfiles.AnyAsync(x => x.UserId == request.UserId, ct)
            || await db.UserWorkspaceProfiles.AnyAsync(x => x.UserId == request.UserId, ct)
            || await db.TelegramChannelAllowedUsers.AnyAsync(x => x.UserId == request.UserId, ct)
            || await db.Jobs.AnyAsync(x => x.CreatorUserId == request.UserId, ct)
            || await db.Jobs.AnyAsync(UserErasureFence.MatchesOwnedJobs<JobEntity>(request.OwnedJobs), ct)
            || await db.Skills.AnyAsync(x => x.OwnerUserId == request.UserId || request.OwnedAgentIds.Contains(x.OwnerAgentId!), ct)
            || await db.EmailAccounts.AnyAsync(x => x.OwnerUserId == request.UserId, ct)
            || await db.Agents.AnyAsync(x => x.OwnerUserId == request.UserId, ct);
        return new UserErasureDispatchResponse(!remaining);
    }
}
