using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

/// <summary>
/// Persistence contract for delegation plans.
/// All write operations are atomic at the row level — node status transitions use optimistic
/// row-version semantics to prevent two workers from double-completing a node.
/// </summary>
public interface IDelegationPlanStore
{
    Task CreatePlanAsync(
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes,
        CancellationToken cancellationToken);

    Task<DelegationPlanEntity?> GetPlanAsync(string planId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DelegationNodeEntity>> GetNodesAsync(string planId, CancellationToken cancellationToken);

    Task<DelegationNodeEntity?> GetNodeByDelegationIdAsync(string delegationId, CancellationToken cancellationToken);

    Task<bool> TryTransitionNodeStatusAsync(
        long nodeRowId,
        DelegationNodeStatus expected,
        DelegationNodeStatus next,
        Action<DelegationNodeEntity> mutate,
        CancellationToken cancellationToken);

    Task MarkNodeRunStartedAsync(string delegationId, string runId, CancellationToken cancellationToken);
    Task MarkNodeWaitingForInputAsync(string delegationId, string runId, CancellationToken cancellationToken);
    /// <summary>Atomically advances the message-recovery state from <paramref name="expectedAttempt"/>.</summary>
    Task<bool> TryAdvanceMessageRecoveryAsync(long nodeRowId, string sourceRunId, int expectedAttempt, CancellationToken cancellationToken);
    /// <summary>Releases a failed fallback-question claim so a later reconciliation tick can retry it.</summary>
    Task ResetMessageRecoveryFallbackAsync(long nodeRowId, string sourceRunId, CancellationToken cancellationToken);

    Task UpdatePlanStatusAsync(
        string planId,
        DelegationPlanStatus status,
        string? failureReason,
        DateTimeOffset? completedAt,
        CancellationToken cancellationToken);

    Task CancelPlanAsync(
        string planId,
        string failureReason,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Atomically writes <paramref name="resumeRunId"/> only when the column is currently null.
    /// Returns <c>true</c> when this caller acquired the resume slot, <c>false</c> otherwise.
    /// </summary>
    Task<bool> TryClaimResumeRunAsync(string planId, string resumeRunId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DelegationPlanEntity>> ListNonTerminalPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Appends a new node to an existing plan. Caller must validate plan state and uniqueness of
    /// the node id beforehand.
    /// </summary>
    Task AddNodeAsync(DelegationNodeEntity node, CancellationToken cancellationToken);
}

public sealed class DelegationPlanStore(RouteDbContext dbContext) : IDelegationPlanStore
{
    public async Task CreatePlanAsync(
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes,
        CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        dbContext.DelegationPlans.Add(plan);
        foreach (var node in nodes)
        {
            dbContext.DelegationNodes.Add(node);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public Task<DelegationPlanEntity?> GetPlanAsync(string planId, CancellationToken cancellationToken)
        => dbContext.DelegationPlans
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.PlanId == planId, cancellationToken);

    public async Task<IReadOnlyList<DelegationNodeEntity>> GetNodesAsync(string planId, CancellationToken cancellationToken)
        => await dbContext.DelegationNodes
            .AsNoTracking()
            .Where(n => n.PlanId == planId)
            .OrderBy(n => n.Id)
            .ToListAsync(cancellationToken);

    public Task<DelegationNodeEntity?> GetNodeByDelegationIdAsync(string delegationId, CancellationToken cancellationToken)
        => dbContext.DelegationNodes
            .AsNoTracking()
            .FirstOrDefaultAsync(n => n.DelegationId == delegationId, cancellationToken);

    public async Task<bool> TryTransitionNodeStatusAsync(
        long nodeRowId,
        DelegationNodeStatus expected,
        DelegationNodeStatus next,
        Action<DelegationNodeEntity> mutate,
        CancellationToken cancellationToken)
    {
        var expectedName = expected.ToString();
        // A read-then-write transition must hold a row lock. Otherwise two scheduler ticks can
        // both observe Blocked and enqueue the same dependent node during fan-in completion.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var entity = await dbContext.DelegationNodes
            .FromSqlInterpolated($"SELECT * FROM \"DelegationNodes\" WHERE \"Id\" = {nodeRowId} AND \"Status\" = {expectedName} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);
        if (entity is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        mutate(entity);
        entity.Status = next.ToString();

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
    }

    public async Task MarkNodeRunStartedAsync(string delegationId, string runId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.DelegationNodes.FirstOrDefaultAsync(n => n.DelegationId == delegationId, cancellationToken);
        if (entity is null || IsTerminalNodeStatus(entity.Status)) return;
        entity.ChildRunId = runId;
        entity.Status = DelegationNodeStatus.Running.ToString();
        entity.StartedAt ??= DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkNodeWaitingForInputAsync(string delegationId, string runId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.DelegationNodes.FirstOrDefaultAsync(n => n.DelegationId == delegationId, cancellationToken);
        if (entity is null || IsTerminalNodeStatus(entity.Status)) return;
        entity.ChildRunId = runId;
        entity.Status = DelegationNodeStatus.WaitingForInput.ToString();
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> TryAdvanceMessageRecoveryAsync(long nodeRowId, string sourceRunId, int expectedAttempt, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var entity = await dbContext.DelegationNodes.FromSqlInterpolated($"SELECT * FROM \"DelegationNodes\" WHERE \"Id\" = {nodeRowId} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);
        if (entity is null || entity.MessageRecoveryAttemptCount != expectedAttempt || (expectedAttempt == 0 && entity.MessageRecoverySourceRunId is not null))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        entity.MessageRecoverySourceRunId ??= sourceRunId;
        entity.MessageRecoveryAttemptCount = expectedAttempt + 1;
        entity.MessageRecoveryEnqueuedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task ResetMessageRecoveryFallbackAsync(long nodeRowId, string sourceRunId, CancellationToken cancellationToken)
    {
        var entity = await dbContext.DelegationNodes.FirstOrDefaultAsync(n => n.Id == nodeRowId
            && n.MessageRecoveryAttemptCount == 2
            && n.MessageRecoverySourceRunId == sourceRunId, cancellationToken);
        if (entity is null) return;
        entity.MessageRecoveryAttemptCount = 1;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static bool IsTerminalNodeStatus(string status)
        => string.Equals(status, DelegationNodeStatus.Completed.ToString(), StringComparison.Ordinal)
            || string.Equals(status, DelegationNodeStatus.Failed.ToString(), StringComparison.Ordinal)
            || string.Equals(status, DelegationNodeStatus.Skipped.ToString(), StringComparison.Ordinal);

    public async Task UpdatePlanStatusAsync(
        string planId,
        DelegationPlanStatus status,
        string? failureReason,
        DateTimeOffset? completedAt,
        CancellationToken cancellationToken)
    {
        var plan = await dbContext.DelegationPlans.FirstOrDefaultAsync(p => p.PlanId == planId, cancellationToken);
        if (plan is null)
        {
            return;
        }

        plan.Status = status.ToString();
        plan.FailureReason = failureReason;
        plan.CompletedAt = completedAt;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task CancelPlanAsync(
        string planId,
        string failureReason,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var plan = await dbContext.DelegationPlans.FirstOrDefaultAsync(p => p.PlanId == planId, cancellationToken);
        if (plan is null)
        {
            return;
        }

        plan.Status = DelegationPlanStatus.Cancelled.ToString();
        plan.FailureReason = failureReason;
        plan.CompletedAt = completedAt;

        var blocked = DelegationNodeStatus.Blocked.ToString();
        var queued = DelegationNodeStatus.Queued.ToString();
        var skipped = DelegationNodeStatus.Skipped.ToString();
        var nodes = await dbContext.DelegationNodes
            .Where(n => n.PlanId == planId && (n.Status == blocked || n.Status == queued))
            .ToListAsync(cancellationToken);

        foreach (var node in nodes)
        {
            node.Status = skipped;
            node.FailureReason = failureReason;
            node.CompletedAt = completedAt;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<bool> TryClaimResumeRunAsync(string planId, string resumeRunId, CancellationToken cancellationToken)
    {
        // SQL UPDATE with a WHERE clause that only matches when the column is still null gives us
        // an atomic single-writer guarantee even if two workers attempt to enqueue the resume run
        // concurrently.
        var rowsAffected = await dbContext.Database.ExecuteSqlRawAsync(
            "UPDATE \"DelegationPlans\" SET \"ResumeRunId\" = {0} WHERE \"PlanId\" = {1} AND \"ResumeRunId\" IS NULL",
            new object[] { resumeRunId, planId },
            cancellationToken);
        return rowsAffected == 1;
    }

    public async Task<IReadOnlyList<DelegationPlanEntity>> ListNonTerminalPlansAsync(CancellationToken cancellationToken)
    {
        var pending = DelegationPlanStatus.Pending.ToString();
        var running = DelegationPlanStatus.Running.ToString();
        return await dbContext.DelegationPlans
            .AsNoTracking()
            .Where(p => p.Status == pending || p.Status == running)
            .ToListAsync(cancellationToken);
    }

    public async Task AddNodeAsync(DelegationNodeEntity node, CancellationToken cancellationToken)
    {
        dbContext.DelegationNodes.Add(node);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public static string SerializeDependencies(IReadOnlyList<string> dependsOn)
        => JsonSerializer.Serialize(dependsOn);

    public static IReadOnlyList<string> DeserializeDependencies(string json)
        => string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<IReadOnlyList<string>>(json) ?? [];

    public static string SerializeOutputNodeIds(IReadOnlyList<string> outputNodeIds)
        => JsonSerializer.Serialize(outputNodeIds);

    public static IReadOnlyList<string>? DeserializeOutputNodeIds(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<IReadOnlyList<string>>(json);

    public static IReadOnlyList<string> ResolveOutputNodeIds(
        string? outputNodeIdsJson,
        string? finalNodeId,
        IReadOnlyList<DelegationPlanNodeSubmission> nodes)
    {
        if (nodes.Count == 0 && string.IsNullOrWhiteSpace(outputNodeIdsJson) && string.IsNullOrWhiteSpace(finalNodeId))
        {
            return [];
        }

        var resolution = DelegationPlanTemplateValidator.ResolveOutputNodes(
            finalNodeId,
            DeserializeOutputNodeIds(outputNodeIdsJson),
            nodes);
        return resolution.IsValid
            ? resolution.OutputNodeIds
            : throw new InvalidOperationException(resolution.Error);
    }

    public static IReadOnlyList<string> ResolveOutputNodeIds(
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes)
        => ResolveOutputNodeIds(
            plan.OutputNodeIdsJson,
            plan.FinalNodeId,
            nodes.Select(node => new DelegationPlanNodeSubmission(
                node.NodeId,
                node.TargetAgentId,
                node.Task,
                DeserializeDependencies(node.DependsOnJson),
                node.ContinueOnFailure,
                node.IncludeConversationHistory)).ToList());
}
