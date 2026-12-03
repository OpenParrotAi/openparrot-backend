using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;

namespace OpenParrot.Route.Services;

public sealed record ScheduledJobState(
    string AgentId,
    string JobId,
    DateTimeOffset? LastScheduledAt,
    DateTimeOffset? LastEnqueuedAt,
    DateTimeOffset UpdatedAt
);

public sealed class ScheduledJobStateStore(RouteDbContext dbContext)
{
    public async Task<IReadOnlyDictionary<(string AgentId, string JobId), ScheduledJobState>> GetStatesAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.ScheduledJobStates
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            x => (x.AgentId, x.JobId),
            x => new ScheduledJobState(x.AgentId, x.JobId, x.LastScheduledAt, x.LastEnqueuedAt, x.UpdatedAt));
    }

    public async Task UpsertAsync(string agentId, string jobId, DateTimeOffset scheduledAt, DateTimeOffset? enqueuedAt, CancellationToken cancellationToken)
    {
        var entity = await dbContext.ScheduledJobStates
            .SingleOrDefaultAsync(x => x.AgentId == agentId && x.JobId == jobId, cancellationToken);

        if (entity is null)
        {
            entity = new ScheduledJobStateEntity
            {
                AgentId = agentId,
                JobId = jobId,
                LastScheduledAt = scheduledAt,
                LastEnqueuedAt = enqueuedAt,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            dbContext.ScheduledJobStates.Add(entity);
        }
        else
        {
            entity.LastScheduledAt = scheduledAt;
            entity.LastEnqueuedAt = enqueuedAt ?? entity.LastEnqueuedAt;
            entity.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}