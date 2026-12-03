using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace OpenParrot.Session.Data;

public sealed class SessionDbContext(DbContextOptions<SessionDbContext> options) : DbContext(options)
{
    public DbSet<ChatSessionEntity> ChatSessions => Set<ChatSessionEntity>();
    public DbSet<ChatNavigationGroupEntity> ChatNavigationGroups => Set<ChatNavigationGroupEntity>();
    public DbSet<SessionMessageEntity> Messages => Set<SessionMessageEntity>();
    public DbSet<AuditEventEntity> AuditEvents => Set<AuditEventEntity>();
    public DbSet<RunStatisticsEntity> RunStatistics => Set<RunStatisticsEntity>();
    public DbSet<TaskStatisticsEntity> TaskStatistics => Set<TaskStatisticsEntity>();
    public DbSet<RunEntity> Runs => Set<RunEntity>();
    public DbSet<RunStepEntity> RunSteps => Set<RunStepEntity>();
    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<UsageRecordEntity> UsageRecords => Set<UsageRecordEntity>();
    public DbSet<UserUsageLimitEntity> UserUsageLimits => Set<UserUsageLimitEntity>();
    public DbSet<UserNotificationEntity> UserNotifications => Set<UserNotificationEntity>();
    public DbSet<SessionHistoryMetricEntity> SessionHistoryMetrics => Set<SessionHistoryMetricEntity>();
    public DbSet<SessionContextCheckpointEntity> SessionContextCheckpoints => Set<SessionContextCheckpointEntity>();
    public DbSet<SessionHistoryCompressionOperationEntity> SessionHistoryCompressionOperations => Set<SessionHistoryCompressionOperationEntity>();
    public DbSet<PendingQuestionEntity> PendingQuestions => Set<PendingQuestionEntity>();
    public DbSet<MonitoringSampleBatchEntity> MonitoringSampleBatches => Set<MonitoringSampleBatchEntity>();
    public DbSet<MonitoringServiceSampleEntity> MonitoringServiceSamples => Set<MonitoringServiceSampleEntity>();
    public DbSet<MonitoringFilesystemSampleEntity> MonitoringFilesystemSamples => Set<MonitoringFilesystemSampleEntity>();
    public DbSet<MonitoringAlertStateEntity> MonitoringAlertStates => Set<MonitoringAlertStateEntity>();
    public DbSet<MonitoringAlertEventEntity> MonitoringAlertEvents => Set<MonitoringAlertEventEntity>();
    public DbSet<MonitoringAlertAcknowledgementEntity> MonitoringAlertAcknowledgements => Set<MonitoringAlertAcknowledgementEntity>();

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
            if (entry.Entity is AuditEventEntity or UsageRecordEntity)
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
        modelBuilder.Entity<ChatNavigationGroupEntity>(entity =>
        {
            entity.ToTable("ChatNavigationGroups");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.UserId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.AgentId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.GroupKey).HasMaxLength(32).IsRequired();
            entity.HasIndex(x => new { x.UserId, x.AgentId, x.GroupKey }).IsUnique();
        });
        modelBuilder.Entity<ChatSessionEntity>(entity =>
        {
            entity.ToTable("ChatSessions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ChatSessionId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.AgentId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(120).IsRequired();
            entity.HasIndex(x => x.ChatSessionId).IsUnique();
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.Channel }).IsUnique().HasFilter("\"IsDefault\" = TRUE");
            entity.HasIndex(x => new { x.UserId, x.AgentId, x.Channel, x.LastActivityAt, x.Id });
            entity.HasIndex(x => new { x.UserId, x.AgentId, x.Channel, x.ProjectId, x.SortPosition, x.Id });
        });
        modelBuilder.Entity<RunStatisticsEntity>(entity =>
        {
            entity.ToTable("RunStatistics");
            entity.HasKey(x => x.RunId);
            entity.Property(x => x.RunId).HasMaxLength(128);
            entity.Property(x => x.AgentId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => x.UserId);
            entity.HasIndex(x => x.AgentId);
        });
        modelBuilder.Entity<TaskStatisticsEntity>(entity =>
        {
            entity.ToTable("TaskStatistics");
            entity.HasKey(x => x.TaskId);
            entity.Property(x => x.TaskId).HasMaxLength(128);
            entity.Property(x => x.AgentId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => x.UserId);
            entity.HasIndex(x => x.AgentId);
        });
        modelBuilder.Entity<SessionMessageEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("SessionMessages");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.MessageId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.RunId).HasMaxLength(64);
            entity.Property(x => x.Content).IsRequired();
            entity.Property(x => x.AttachmentsJson);
            entity.HasIndex(x => x.MessageId).IsUnique();
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.Channel, x.ChatSessionId, x.Timestamp });
        });

        modelBuilder.Entity<AuditEventEntity>(entity =>
        {
            entity.ToTable("AuditEvents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.EventId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Service).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Scope).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Action).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Details).IsRequired();
            entity.HasIndex(x => x.EventId).IsUnique();
            entity.HasIndex(x => x.Timestamp);
        });

        modelBuilder.Entity<RunEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("Runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.RunId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.JobId).HasMaxLength(128);
            entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.HasIndex(x => x.RunId).IsUnique();
            entity.HasIndex(x => new { x.AgentId, x.CreatedAt });
            entity.HasIndex(x => new { x.AgentId, x.JobId, x.CreatedAt });
            entity.HasIndex(x => new { x.Status, x.CompletedAt });
        });

        modelBuilder.Entity<RunStepEntity>(entity =>
        {
            entity.ToTable("RunSteps");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.StepId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.RunId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Name).HasMaxLength(128);
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.Model).HasMaxLength(128);
            entity.HasIndex(x => x.StepId).IsUnique();
            entity.HasIndex(x => new { x.RunId, x.StepOrder });
        });

        modelBuilder.Entity<TaskEntity>(entity =>
        {
            entity.ToTable("Tasks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.TaskId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Title).IsRequired().HasMaxLength(255);
            entity.Property(x => x.Description).IsRequired().HasMaxLength(1000);
            entity.Property(x => x.RunId).HasMaxLength(64);
            entity.Property(x => x.ResultSummary);
            entity.Property(x => x.FailureReason).HasMaxLength(2048);
            entity.Property(x => x.ConfiguredArtifactsJson);
            entity.HasIndex(x => x.TaskId).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.Status, x.CreatedAt });
            entity.HasIndex(x => new { x.AgentId, x.Status, x.CreatedAt });
        });
        modelBuilder.Entity<UserNotificationEntity>(entity =>
        {
            entity.ToTable("UserNotifications");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.NotificationId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Source).IsRequired().HasMaxLength(32);
            entity.Property(x => x.Severity).IsRequired().HasMaxLength(32);
            entity.Property(x => x.Title).IsRequired().HasMaxLength(200);
            entity.Property(x => x.Message).IsRequired().HasMaxLength(1000);
            entity.Property(x => x.AgentId).HasMaxLength(128);
            entity.Property(x => x.TaskId).HasMaxLength(64);
            entity.Property(x => x.JobId).HasMaxLength(128);
            entity.Property(x => x.RunId).HasMaxLength(64);
            entity.Property(x => x.PlanId).HasMaxLength(64);
            entity.Property(x => x.TemplateId).HasMaxLength(128);
            entity.HasIndex(x => x.NotificationId).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.CreatedAt });
            entity.HasIndex(x => new { x.UserId, x.ReadAt });
        });

        modelBuilder.Entity<PendingQuestionEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("PendingQuestions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.QuestionId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.RunId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.ToolCallId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.OwnerAgentId).HasMaxLength(128);
            entity.Property(x => x.AskingAgentDisplayName).HasMaxLength(200);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.QuestionsJson).IsRequired();
            entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.Property(x => x.WorkflowPlanId).HasMaxLength(64);
            entity.Property(x => x.WorkflowNodeId).HasMaxLength(64);
            entity.Property(x => x.JobId).HasMaxLength(128);
            entity.Property(x => x.NotificationId).HasMaxLength(64);
            entity.HasIndex(x => x.QuestionId).IsUnique();
            entity.HasIndex(x => x.RunId);
            entity.HasIndex(x => new { x.UserId, x.State, x.CreatedAt });
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.State });
            entity.HasIndex(x => new { x.WorkflowPlanId, x.State });
            entity.HasIndex(x => new { x.OwnerAgentId, x.UserId, x.State });
        });

        modelBuilder.Entity<SessionHistoryMetricEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("SessionHistoryMetrics");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.RunId).HasMaxLength(64);
            entity.Property(x => x.NotificationId).HasMaxLength(64);
            entity.Property(x => x.Provenance).HasDefaultValue(0);
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.Channel, x.ChatSessionId }).IsUnique();
        });

        modelBuilder.Entity<SessionContextCheckpointEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("SessionContextCheckpoints");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Summary).IsRequired();
            entity.Property(x => x.SourceOperationId).IsRequired().HasMaxLength(64);
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.Channel, x.ChatSessionId }).IsUnique();
        });

        modelBuilder.Entity<SessionHistoryCompressionOperationEntity>(entity =>
        {
            entity.HasIndex(x => x.ChatSessionId);
            entity.ToTable("SessionHistoryCompressionOperations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OperationId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.WorkerId).HasMaxLength(128);
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.Model).HasMaxLength(128);
            entity.Property(x => x.ErrorCode).HasMaxLength(128);
            entity.Property(x => x.ErrorMessage).HasMaxLength(1000);
            entity.HasIndex(x => x.OperationId).IsUnique();
            entity.HasIndex(x => new { x.AgentId, x.UserId, x.Channel, x.RequestedAt });
            entity.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
        });

        modelBuilder.Entity<UsageRecordEntity>(entity =>
        {
            entity.ToTable("UsageRecords");
            entity.Property(x => x.ChatSessionId).HasMaxLength(64);
            entity.HasIndex(x => x.ChatSessionId);
            entity.HasKey(x => x.Id);
            entity.Property(x => x.UsageId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.RunId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.StepId).HasMaxLength(64);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.Property(x => x.Provider).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Model).IsRequired().HasMaxLength(128);
            entity.Property(x => x.JobId).HasMaxLength(128);
            entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.HasIndex(x => x.UsageId).IsUnique();
            entity.HasIndex(x => x.OccurredAt);
            entity.HasIndex(x => new { x.Provider, x.Model, x.OccurredAt });
            entity.HasIndex(x => new { x.AgentId, x.OccurredAt });
            entity.HasIndex(x => new { x.UserId, x.OccurredAt });
        });

        modelBuilder.Entity<MonitoringSampleBatchEntity>(entity =>
        {
            entity.ToTable("MonitoringSampleBatches");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.BatchId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.DeploymentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.CollectorId).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => x.BatchId).IsUnique();
            entity.HasIndex(x => new { x.DeploymentId, x.CollectedAt });
        });

        modelBuilder.Entity<MonitoringServiceSampleEntity>(entity =>
        {
            entity.ToTable("MonitoringServiceSamples");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ServiceKey).IsRequired().HasMaxLength(128);
            entity.Property(x => x.InstanceId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.ContainerId).HasMaxLength(128);
            entity.Property(x => x.State).IsRequired().HasMaxLength(32);
            entity.Property(x => x.Health).HasMaxLength(32);
            entity.Property(x => x.Error).HasMaxLength(1000);
            entity.HasIndex(x => new { x.BatchId, x.InstanceId }).IsUnique();
            entity.HasIndex(x => new { x.ServiceKey, x.BatchId });
            entity.HasOne<MonitoringSampleBatchEntity>().WithMany().HasForeignKey(x => x.BatchId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MonitoringFilesystemSampleEntity>(entity =>
        {
            entity.ToTable("MonitoringFilesystemSamples");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.FilesystemKey).IsRequired().HasMaxLength(128);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.Error).HasMaxLength(1000);
            entity.HasIndex(x => new { x.BatchId, x.FilesystemKey }).IsUnique();
            entity.HasOne<MonitoringSampleBatchEntity>().WithMany().HasForeignKey(x => x.BatchId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MonitoringAlertStateEntity>(entity =>
        {
            entity.ToTable("MonitoringAlertStates");
            entity.HasKey(x => x.AlertKey);
            entity.Property(x => x.AlertKey).HasMaxLength(384);
            entity.Property(x => x.TargetKind).IsRequired().HasMaxLength(32);
            entity.Property(x => x.TargetId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Metric).IsRequired().HasMaxLength(64);
            entity.HasIndex(x => new { x.State, x.UpdatedAt });
        });

        modelBuilder.Entity<MonitoringAlertEventEntity>(entity =>
        {
            entity.ToTable("MonitoringAlertEvents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.EventId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.AlertKey).IsRequired().HasMaxLength(384);
            entity.Property(x => x.TargetKind).IsRequired().HasMaxLength(32);
            entity.Property(x => x.TargetId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Metric).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Title).IsRequired().HasMaxLength(200);
            entity.Property(x => x.Message).IsRequired().HasMaxLength(1000);
            entity.HasIndex(x => x.EventId).IsUnique();
            entity.HasIndex(x => x.OccurredAt);
            entity.HasIndex(x => new { x.AlertKey, x.OccurredAt });
        });

        modelBuilder.Entity<MonitoringAlertAcknowledgementEntity>(entity =>
        {
            entity.ToTable("MonitoringAlertAcknowledgements");
            entity.HasKey(x => new { x.EventId, x.UserId });
            entity.Property(x => x.EventId).HasMaxLength(64);
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.HasOne<MonitoringAlertEventEntity>().WithMany().HasPrincipalKey(x => x.EventId).HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserUsageLimitEntity>(entity =>
        {
            entity.ToTable("UserUsageLimits");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.Property(x => x.Kind).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
        });
    }
}
