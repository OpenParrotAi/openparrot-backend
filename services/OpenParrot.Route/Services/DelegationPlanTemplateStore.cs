using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

/// <summary>
/// Persistence contract for visually-authored delegation plan templates. Templates are reusable;
/// instantiating one creates a regular <see cref="DelegationPlanEntity"/>.
/// </summary>
public interface IDelegationPlanTemplateStore
{
    Task<IReadOnlyList<DelegationPlanTemplateEntity>> ListAsync(string ownerUserId, CancellationToken cancellationToken);
    Task<IReadOnlyList<DelegationPlanTemplateEntity>> ListVisibleAsync(string userId, CancellationToken cancellationToken);
    Task<DelegationPlanTemplateEntity?> GetByShortNameAsync(string shortName, CancellationToken cancellationToken);
    Task<DelegationPlanTemplateEntity?> GetAsync(string templateId, CancellationToken cancellationToken);
    Task UpsertAsync(DelegationPlanTemplateEntity entity, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(string templateId, string ownerUserId, CancellationToken cancellationToken);
    Task<IReadOnlyList<DelegationPlanEntity>> ListRunsAsync(string templateId, string ownerUserId, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<DelegationPlanEntity>> ListRunsAsync(string templateId, int limit, CancellationToken cancellationToken);
    Task<bool> IsSharedWithUserAsync(string templateId, string userId, CancellationToken cancellationToken);
}

public sealed class DelegationPlanTemplateStore(RouteDbContext dbContext) : IDelegationPlanTemplateStore
{
    public async Task<IReadOnlyList<DelegationPlanTemplateEntity>> ListAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.DelegationPlanTemplates
            .AsNoTracking()
            .Where(t => t.OwnerUserId == ownerUserId)
            .ToListAsync(cancellationToken);
        return rows.OrderByDescending(t => t.UpdatedAt).ToList();
    }

    public Task<DelegationPlanTemplateEntity?> GetAsync(string templateId, CancellationToken cancellationToken)
        => dbContext.DelegationPlanTemplates
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TemplateId == templateId, cancellationToken);

    public async Task<IReadOnlyList<DelegationPlanTemplateEntity>> ListVisibleAsync(string userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.DelegationPlanTemplates.AsNoTracking()
            .Where(t => t.OwnerUserId == userId
                || t.Availability == WorkflowAvailability.Global.ToString()
                || dbContext.DelegationPlanTemplateShares.Any(grant => grant.TemplateId == t.TemplateId && grant.GranteeUserId == userId))
            .ToListAsync(cancellationToken);
        return rows.OrderByDescending(t => t.UpdatedAt).ToList();
    }

    public Task<DelegationPlanTemplateEntity?> GetByShortNameAsync(string shortName, CancellationToken cancellationToken)
        => dbContext.DelegationPlanTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.ShortName == shortName, cancellationToken);

    public async Task UpsertAsync(DelegationPlanTemplateEntity entity, CancellationToken cancellationToken)
    {
        var existing = await dbContext.DelegationPlanTemplates
            .FirstOrDefaultAsync(t => t.TemplateId == entity.TemplateId, cancellationToken);
        if (existing is null)
        {
            dbContext.DelegationPlanTemplates.Add(entity);
        }
        else
        {
            existing.Name = entity.Name;
            existing.Description = entity.Description;
            existing.OwnerAgentId = entity.OwnerAgentId;
            existing.ShortName = entity.ShortName;
            existing.Availability = entity.Availability;
            existing.Editability = entity.Editability;
            existing.FinalNodeId = entity.FinalNodeId;
            existing.OutputNodeIdsJson = entity.OutputNodeIdsJson;
            existing.NodesJson = entity.NodesJson;
            existing.LayoutJson = entity.LayoutJson;
            existing.UpdatedAt = entity.UpdatedAt;
        }
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(string templateId, string ownerUserId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.DelegationPlanTemplates
            .FirstOrDefaultAsync(t => t.TemplateId == templateId && t.OwnerUserId == ownerUserId, cancellationToken);
        if (entity is null)
        {
            return false;
        }
        dbContext.DelegationPlanTemplates.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<DelegationPlanEntity>> ListRunsAsync(string templateId, string ownerUserId, int limit, CancellationToken cancellationToken)
        => await dbContext.DelegationPlans
            .AsNoTracking()
            .Where(p => p.TemplateId == templateId && p.OwnerUserId == ownerUserId)
            .OrderByDescending(p => p.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DelegationPlanEntity>> ListRunsAsync(string templateId, int limit, CancellationToken cancellationToken)
    {
        var rows = await dbContext.DelegationPlans.AsNoTracking().Where(p => p.TemplateId == templateId).ToListAsync(cancellationToken);
        return rows.OrderByDescending(p => p.CreatedAt).Take(limit).ToList();
    }

    public Task<bool> IsSharedWithUserAsync(string templateId, string userId, CancellationToken cancellationToken)
        => dbContext.DelegationPlanTemplateShares.AnyAsync(x => x.TemplateId == templateId && x.GranteeUserId == userId, cancellationToken);

    public static string SerializeNodes(IReadOnlyList<DelegationPlanNodeSubmission> nodes)
        => JsonSerializer.Serialize(nodes);

    public static IReadOnlyList<DelegationPlanNodeSubmission> DeserializeNodes(string json)
        => string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<IReadOnlyList<DelegationPlanNodeSubmission>>(json) ?? [];

    public static string SerializeLayout(IReadOnlyList<DelegationPlanTemplateNodeLayout> layout)
        => JsonSerializer.Serialize(layout);

    public static IReadOnlyList<DelegationPlanTemplateNodeLayout> DeserializeLayout(string json)
        => string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<IReadOnlyList<DelegationPlanTemplateNodeLayout>>(json) ?? [];
}
