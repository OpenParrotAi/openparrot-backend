using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace OpenParrot.Route.Data;

public sealed class RouteDbContext(DbContextOptions<RouteDbContext> options) : DbContext(options)
{
    public DbSet<RouteChatActivity> ChatActivities => Set<RouteChatActivity>();
    public DbSet<RouteQueueItem> QueueItems => Set<RouteQueueItem>();
    public DbSet<DeadLetterItem> DeadLetters => Set<DeadLetterItem>();
    public DbSet<ScheduledJobStateEntity> ScheduledJobStates => Set<ScheduledJobStateEntity>();
    public DbSet<RouteIdempotencyRecord> RouteIdempotencyRecords => Set<RouteIdempotencyRecord>();
    public DbSet<RouteScopeGateEntity> ScopeGates => Set<RouteScopeGateEntity>();
    public DbSet<DelegationPlanEntity> DelegationPlans => Set<DelegationPlanEntity>();
    public DbSet<DelegationNodeEntity> DelegationNodes => Set<DelegationNodeEntity>();
    public DbSet<DelegationPlanTemplateEntity> DelegationPlanTemplates => Set<DelegationPlanTemplateEntity>();
    public DbSet<WorkflowResultPublicationEntity> WorkflowResultPublications => Set<WorkflowResultPublicationEntity>();
    public DbSet<WorkflowResultShareEntity> WorkflowResultShares => Set<WorkflowResultShareEntity>();
    public DbSet<DelegationPlanTemplateShareEntity> DelegationPlanTemplateShares => Set<DelegationPlanTemplateShareEntity>();
    public DbSet<StandaloneDelegationEntity> StandaloneDelegations => Set<StandaloneDelegationEntity>();
    public DbSet<RouteSecurityAuditOutboxEntity> SecurityAuditOutbox => Set<RouteSecurityAuditOutboxEntity>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
        => SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => SaveChangesAsync(true, cancellationToken);

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (!Database.IsRelational()) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        await using var ownedTransaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken) : null;
        var transaction = Database.CurrentTransaction!.GetDbTransaction();
        var entries = ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified).ToArray();
        var keys = entries.SelectMany(entry => entry.Properties
            .Where(p => p.CurrentValue is string value && !string.IsNullOrWhiteSpace(value))
            .Select(p => UserErasureFence.ResourceKey(p.Metadata.Name, (string)p.CurrentValue!,
                entry.Metadata.FindProperty("AgentId") is not null ? entry.Property("AgentId").CurrentValue as string : null))
            .OfType<string>()).Distinct().OrderBy(key => key.StartsWith("RunId:") || key.StartsWith("AgentId:") || key.StartsWith("PlanId:") || key.StartsWith("TemplateId:") || key.StartsWith("ChatSessionId:") || key.StartsWith("ProjectId:") || key.StartsWith("JobId:") ? 1 : 0).ThenBy(key => key, StringComparer.Ordinal).ToArray();
        var erased = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
            if (await UserErasureFence.LockAndCheckAsync(Database.GetDbConnection(), transaction, key, cancellationToken)) erased.Add(key);
        foreach (var entry in entries)
        {
            if (!entry.Properties.Any(p => p.CurrentValue is string value
                && UserErasureFence.ResourceKey(p.Metadata.Name, value,
                    entry.Metadata.FindProperty("AgentId") is not null ? entry.Property("AgentId").CurrentValue as string : null) is string key && erased.Contains(key))) continue;
            if (entry.Entity is RouteSecurityAuditOutboxEntity)
            {
                foreach (var name in new[] { "UserId", "AgentId", "ChatSessionId", "RunId", "StepId", "JobId", "CorrelationId" })
                    if (entry.Metadata.FindProperty(name) is { } property)
                        entry.Property(name).CurrentValue = property.IsNullable ? null : UserErasureFence.Anonymous;
                if (entry.Metadata.FindProperty("Details") is not null)
                    entry.Property("Details").CurrentValue = UserErasureFence.RedactedDetails;
            }
            else throw new InvalidOperationException("User data has been permanently erased.");
        }
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (ownedTransaction is not null) await ownedTransaction.CommitAsync(cancellationToken);
        return result;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserErasureTombstone>().ToTable("UserErasureTombstones");
        modelBuilder.Entity<ProjectRunEntity>(e => { e.ToTable("ProjectRuns"); e.HasKey(x => x.RunId); e.HasIndex(x => x.UserId); });
        modelBuilder.Entity<ProjectRetrievalEntity>(e => { e.ToTable("ProjectRetrievalBudgets"); e.HasKey(x => x.BudgetId); e.HasIndex(x => x.UserId); });
        modelBuilder.Entity<RouteChatActivity>(entity =>
        {
            entity.HasKey(x => x.QueueItemId);
            entity.Property(x => x.QueueItemId).ValueGeneratedNever();
            entity.HasIndex(x => x.ChatSessionId);
        });
        modelBuilder.Entity<RouteQueueItem>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("RouteQueueItems");
            entity.Property(x => x.ProcessGeneration).HasMaxLength(32);
            entity.Property(x => x.RunId).HasMaxLength(64);
            entity.HasIndex(x => new { x.ProcessGeneration, x.Id });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.JobId).HasMaxLength(128);
            entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.Property(x => x.WorkflowPlanId).HasMaxLength(64);
            entity.Property(x => x.WorkflowNodeId).HasMaxLength(128);
            entity.Property(x => x.WorkflowArtifactPlanId).HasMaxLength(64);
            entity.Property(x => x.WorkflowArtifactNodeId).HasMaxLength(128);
            entity.Property(x => x.DelegationOwnerAgentId).HasMaxLength(128);
            entity.Property(x => x.Message).IsRequired();
            entity.Property(x => x.AttachmentsJson);
            entity.Property(x => x.SuppressUserVisibleOutput).HasDefaultValue(false);
            entity.Property(x => x.PersistRequestMessageToSession).HasDefaultValue(true);
            entity.Property(x => x.LoadConversationHistory).HasDefaultValue(true);
            entity.Property(x => x.Purpose).HasDefaultValue(0);
            entity.Property(x => x.HistoryCompressionOperationId).HasMaxLength(64);
            entity.Property(x => x.AttemptCount).HasDefaultValue(0);
            entity.HasIndex(x => new { x.AgentId, x.EnqueuedAt });
        });

        modelBuilder.Entity<DeadLetterItem>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("DeadLetterItems");
            entity.HasIndex(x => x.ClaimedQueueItemId).IsUnique();
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.JobId).HasMaxLength(128);
            entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.Property(x => x.WorkflowPlanId).HasMaxLength(64);
            entity.Property(x => x.WorkflowNodeId).HasMaxLength(128);
            entity.Property(x => x.WorkflowArtifactPlanId).HasMaxLength(64);
            entity.Property(x => x.WorkflowArtifactNodeId).HasMaxLength(128);
            entity.Property(x => x.DelegationOwnerAgentId).HasMaxLength(128);
            entity.Property(x => x.Message).IsRequired();
            entity.Property(x => x.AttachmentsJson);
            entity.Property(x => x.SuppressUserVisibleOutput).HasDefaultValue(false);
            entity.Property(x => x.PersistRequestMessageToSession).HasDefaultValue(true);
            entity.Property(x => x.LoadConversationHistory).HasDefaultValue(true);
            entity.Property(x => x.Purpose).HasDefaultValue(0);
            entity.Property(x => x.HistoryCompressionOperationId).HasMaxLength(64);
            entity.Property(x => x.LastError).IsRequired();
            entity.HasIndex(x => x.FailedAt);
            entity.HasIndex(x => x.AgentId);
        });

        modelBuilder.Entity<ScheduledJobStateEntity>(entity =>
        {
            entity.ToTable("ScheduledJobStates");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.JobId).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => new { x.AgentId, x.JobId }).IsUnique();
        });

        modelBuilder.Entity<RouteIdempotencyRecord>(entity =>
        {
            entity.ToTable("RouteIdempotencyRecords");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(128);
            entity.Property(x => x.RequestHash).IsRequired().HasMaxLength(64);
            entity.Property(x => x.RequestId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.QueueName).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => x.IdempotencyKey).IsUnique();
            entity.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<RouteScopeGateEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("RouteScopeGates");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.CompressionOperationId).IsRequired().HasMaxLength(64);
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.Channel, x.ChatSessionId }).IsUnique();
            entity.HasIndex(x => x.LeaseExpiresAt);
        });

        modelBuilder.Entity<DelegationPlanEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("DelegationPlans");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.PlanId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.OwnerAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.DelegationOwnerAgentId).HasMaxLength(128);
            entity.Property(x => x.OwnerUserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.OwnerRunId).HasMaxLength(64);
            entity.Property(x => x.OwnerToolCallId).HasMaxLength(64);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(32);
            entity.Property(x => x.FinalNodeId).HasMaxLength(128);
            entity.Property(x => x.OutputNodeIdsJson);
            entity.Property(x => x.UserPromptSnapshot).IsRequired();
            entity.Property(x => x.ResumeRunId).HasMaxLength(64);
            entity.Property(x => x.Input);
            entity.Property(x => x.ResumeAgentId).HasMaxLength(128);
            entity.Property(x => x.ResumeCorrelationId).HasMaxLength(128);
            entity.Property(x => x.ResumeJobId).HasMaxLength(128);
            entity.Property(x => x.TemplateId).HasMaxLength(64);
            entity.HasIndex(x => x.PlanId).IsUnique();
            entity.HasIndex(x => x.Status);
            entity.HasIndex(x => x.TemplateId);
        });

        modelBuilder.Entity<DelegationNodeEntity>(entity =>
        {
            entity.ToTable("DelegationNodes");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.PlanId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.NodeId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.TargetAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Task).IsRequired();
            entity.Property(x => x.DependsOnJson).IsRequired();
            entity.Property(x => x.IncludeConversationHistory).HasDefaultValue(false);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(32);
            entity.Property(x => x.DelegationId).HasMaxLength(64);
            entity.Property(x => x.ChildRunId).HasMaxLength(64);
            entity.Property(x => x.MessageRecoverySourceRunId).HasMaxLength(64);
            entity.Property(x => x.MessageRecoveryAttemptCount).HasDefaultValue(0);
            entity.HasIndex(x => x.MessageRecoverySourceRunId);
            entity.HasIndex(x => new { x.PlanId, x.NodeId }).IsUnique();
            entity.HasIndex(x => x.DelegationId);
        });

        modelBuilder.Entity<DelegationPlanTemplateEntity>(entity =>
        {
            entity.ToTable("DelegationPlanTemplates");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.TemplateId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.OwnerUserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.OwnerAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Name).IsRequired().HasMaxLength(256);
            entity.Property(x => x.ShortName).HasMaxLength(128);
            entity.Property(x => x.Availability).IsRequired().HasMaxLength(32).HasDefaultValue("User");
            entity.Property(x => x.Editability).IsRequired().HasMaxLength(32).HasDefaultValue("User");
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.FinalNodeId).HasMaxLength(128);
            entity.Property(x => x.OutputNodeIdsJson);
            entity.Property(x => x.NodesJson).IsRequired();
            entity.Property(x => x.LayoutJson).IsRequired();
            entity.HasIndex(x => x.TemplateId).IsUnique();
            entity.HasIndex(x => x.ShortName).IsUnique();
            entity.HasIndex(x => x.OwnerUserId);
        });

        modelBuilder.Entity<WorkflowResultPublicationEntity>(entity =>
        {
            entity.ToTable("WorkflowResultPublications");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.PlanId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.OwnerUserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.TemplateId).HasMaxLength(64);
            entity.Property(x => x.WorkflowName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(32);
            entity.HasIndex(x => x.PlanId).IsUnique();
            entity.HasIndex(x => new { x.OwnerUserId, x.DeletedAt, x.CompletedAt });
        });

        modelBuilder.Entity<WorkflowResultShareEntity>(entity =>
        {
            entity.ToTable("WorkflowResultShares");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.PlanId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.GranteeUserId).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => new { x.PlanId, x.GranteeUserId }).IsUnique();
            entity.HasIndex(x => x.GranteeUserId);
        });

        modelBuilder.Entity<DelegationPlanTemplateShareEntity>(entity =>
        {
            entity.ToTable("DelegationPlanTemplateShares");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.TemplateId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.GranteeUserId).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => new { x.TemplateId, x.GranteeUserId }).IsUnique();
            entity.HasIndex(x => x.GranteeUserId);
        });

        modelBuilder.Entity<StandaloneDelegationEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("StandaloneDelegations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DelegationId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.SourceAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.TargetAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.OwnerAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.SourceRunId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.SourceToolCallId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.SourceCorrelationId).HasMaxLength(128);
            entity.Property(x => x.SourceJobId).HasMaxLength(128);
            entity.Property(x => x.SourceWorkflowPlanId).HasMaxLength(64);
            entity.Property(x => x.SourceWorkflowNodeId).HasMaxLength(128);
            entity.Property(x => x.SourceWorkflowArtifactPlanId).HasMaxLength(64);
            entity.Property(x => x.SourceWorkflowArtifactNodeId).HasMaxLength(128);
            entity.Property(x => x.DeliveryState).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ChildStatus).HasMaxLength(32);
            entity.Property(x => x.ChildRunId).HasMaxLength(64);
            entity.Property(x => x.ResumeIdempotencyKey).HasMaxLength(128);
            entity.Property(x => x.ResumeRequestId).HasMaxLength(64);
            entity.HasIndex(x => x.DelegationId).IsUnique();
            entity.HasIndex(x => x.DeliveryState);
            entity.HasIndex(x => x.SourceWorkflowPlanId);
        });

        modelBuilder.Entity<RouteSecurityAuditOutboxEntity>(entity =>
        {
            entity.ToTable("SecurityAuditOutbox");
            entity.HasKey(x => x.EventId);
            entity.Property(x => x.EventId).HasMaxLength(64);
            entity.Property(x => x.Scope).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Action).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(32);
            entity.Property(x => x.Details).IsRequired().HasMaxLength(1000);
            entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            entity.HasIndex(x => new { x.DeliveredAt, x.NextAttemptAt });
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => x.DeadLetteredAt);
        });
    }
}

public sealed class RouteSecurityAuditOutboxEntity
{
    public string EventId { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string Status { get; set; } = "success";
    public string Details { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? DeadLetteredAt { get; set; }
    public string? LastErrorCode { get; set; }
}
