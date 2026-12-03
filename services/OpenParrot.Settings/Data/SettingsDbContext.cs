using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Data;

public sealed class SettingsDbContext(DbContextOptions<SettingsDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<BillingCurrencyEntity> BillingCurrencies => Set<BillingCurrencyEntity>();
    public DbSet<UserLocalizationEntity> UserLocalizations => Set<UserLocalizationEntity>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<AgentEntity> Agents => Set<AgentEntity>();
    public DbSet<AgentAvatarEntity> AgentAvatars => Set<AgentAvatarEntity>();
    public DbSet<WorkspaceSettingsEntity> WorkspaceSettings => Set<WorkspaceSettingsEntity>();
    public DbSet<AgentDocumentEntity> AgentDocuments => Set<AgentDocumentEntity>();
    public DbSet<ProviderSettingsEntity> ProviderSettings => Set<ProviderSettingsEntity>();
    public DbSet<WebSearchSettingsEntity> WebSearchSettings => Set<WebSearchSettingsEntity>();
    public DbSet<TelegramChannelSettingsEntity> TelegramChannels => Set<TelegramChannelSettingsEntity>();
    public DbSet<TelegramChannelAllowedUserEntity> TelegramChannelAllowedUsers => Set<TelegramChannelAllowedUserEntity>();
    public DbSet<EmailAccountSettingsEntity> EmailAccounts => Set<EmailAccountSettingsEntity>();
    public DbSet<AgentChannelBindingEntity> AgentChannelBindings => Set<AgentChannelBindingEntity>();
    public DbSet<AgentEmailBindingExtrasEntity> AgentEmailBindingExtras => Set<AgentEmailBindingExtrasEntity>();
    public DbSet<EmailAccountPollingStateEntity> EmailAccountPollingStates => Set<EmailAccountPollingStateEntity>();
    public DbSet<EmailRoutingRuleEntity> EmailRoutingRules => Set<EmailRoutingRuleEntity>();
    public DbSet<JobEntity> Jobs => Set<JobEntity>();
    public DbSet<UserAgentAssignmentEntity> UserAgentAssignments => Set<UserAgentAssignmentEntity>();
    public DbSet<UserAgentMemoryDocumentEntity> UserAgentMemoryDocuments => Set<UserAgentMemoryDocumentEntity>();
    public DbSet<UserVaultProfileEntity> UserVaultProfiles => Set<UserVaultProfileEntity>();
    public DbSet<UserWorkspaceProfileEntity> UserWorkspaceProfiles => Set<UserWorkspaceProfileEntity>();
    public DbSet<SkillEntity> Skills => Set<SkillEntity>();
    public DbSet<ToolEntity> Tools => Set<ToolEntity>();
    public DbSet<ExternalToolRuntimeConfigEntity> ExternalToolRuntimeConfigs => Set<ExternalToolRuntimeConfigEntity>();
    public DbSet<McpServerEntity> McpServers => Set<McpServerEntity>();
    public DbSet<MonitoringSettingsEntity> MonitoringSettings => Set<MonitoringSettingsEntity>();
    public DbSet<SettingsSecurityAuditOutboxEntity> SecurityAuditOutbox => Set<SettingsSecurityAuditOutboxEntity>();
    public DbSet<SettingsUserErasureTombstoneEntity> UserErasureTombstones => Set<SettingsUserErasureTombstoneEntity>();

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => SaveChangesAsync(true, cancellationToken);

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        AddSecurityAuditEvents();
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
            if (entry.Entity is SettingsSecurityAuditOutboxEntity)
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
        ProjectModel.Configure(modelBuilder);
        modelBuilder.Entity<BillingCurrencyEntity>(entity =>
        {
            entity.ToTable("BillingCurrency");
            entity.HasData(new BillingCurrencyEntity { Id = 1, CurrencyCode = "USD", Locked = true });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.CurrencyCode).HasMaxLength(3).IsRequired();
        });
        modelBuilder.Entity<UserLocalizationEntity>(entity =>
        {
            entity.ToTable("UserLocalizations");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.Property(x => x.PreferencesJson).IsRequired();
        });
        modelBuilder.Entity<WorkspaceSettingsEntity>(entity =>
        {
            entity.ToTable("WorkspaceSettings");
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(128);
            entity.Property(x => x.GlobalInstructions).IsRequired();
            entity.Property(x => x.ChatHistoryWarningEnabled).HasDefaultValue(true);
            entity.Property(x => x.ChatHistoryWarningInputTokenThreshold).HasDefaultValue(80000);
        });

        modelBuilder.Entity<AgentEntity>(entity =>
        {
            entity.ToTable("Agents");
            entity.HasKey(x => x.AgentId);
            entity.Property(x => x.AgentId).HasMaxLength(128);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.Provider).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Model).IsRequired().HasMaxLength(256);
            entity.Property(x => x.SecondaryProvider).HasMaxLength(64);
            entity.Property(x => x.SecondaryModel).HasMaxLength(256);
            entity.Property(x => x.Kind).IsRequired().HasMaxLength(32).HasDefaultValue(AgentKind.UserAgent.ToString());
            entity.Property(x => x.ToolAllowlistJson).IsRequired();
            entity.Property(x => x.SkillAllowlistJson).IsRequired();
            entity.Property(x => x.DelegationAllowlistJson).IsRequired();
            entity.Property(x => x.AllowedToolRiskLevelsJson).IsRequired();
            entity.Property(x => x.OwnerUserId).HasMaxLength(64);
            entity.HasIndex(x => x.OwnerUserId);
        });

        modelBuilder.Entity<AgentAvatarEntity>(entity =>
        {
            entity.ToTable("AgentAvatars");
            entity.HasKey(x => x.AgentId);
            entity.Property(x => x.AgentId).HasMaxLength(128);
            entity.Property(x => x.ContentType).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Content).IsRequired();
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentDocumentEntity>(entity =>
        {
            entity.ToTable("AgentDocuments");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.DocumentType).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ContentFormat).IsRequired().HasMaxLength(64);
            entity.Property(x => x.ContentText).IsRequired();
            entity.Property(x => x.ETag).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => new { x.AgentId, x.DocumentType }).IsUnique();
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProviderSettingsEntity>(entity =>
        {
            entity.ToTable("ProviderSettings");
            entity.HasKey(x => x.Provider);
            entity.Property(x => x.Provider).HasMaxLength(64);
            entity.Property(x => x.AvailableModelsJson).IsRequired();
            entity.Property(x => x.EnabledModelsJson).IsRequired();
            entity.Property(x => x.ModelPricingJson).IsRequired();
            entity.Property(x => x.BaseUrl).HasMaxLength(512);
            entity.Property(x => x.MonthlyMoneyCap);
            entity.Property(x => x.MonthlyTokenCap);
        });

        modelBuilder.Entity<WebSearchSettingsEntity>(entity =>
        {
            entity.ToTable("WebSearchSettings");
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(128);
            entity.Property(x => x.Provider).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ExternalToolName).HasMaxLength(256);
            entity.Property(x => x.SearchDepth).IsRequired().HasMaxLength(32);
        });

        modelBuilder.Entity<TelegramChannelSettingsEntity>(entity =>
        {
            entity.ToTable("TelegramChannels");
            entity.HasKey(x => x.ChannelId);
            entity.Property(x => x.ChannelId).HasMaxLength(128);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.ParseMode).HasMaxLength(64);
        });

        modelBuilder.Entity<TelegramChannelAllowedUserEntity>(entity =>
        {
            entity.ToTable("TelegramChannelAllowedUsers");
            entity.HasKey(x => new { x.ChannelId, x.ChatId });
            entity.Property(x => x.ChannelId).HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(64);
            entity.HasIndex(x => new { x.ChannelId, x.UserId });
            entity.HasOne<TelegramChannelSettingsEntity>()
                .WithMany()
                .HasForeignKey(x => x.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentChannelBindingEntity>(entity =>
        {
            entity.ToTable("AgentChannelBindings");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.ChannelKind).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ChannelId).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => new { x.AgentId, x.ChannelKind }).IsUnique();
            entity.HasIndex(x => new { x.ChannelKind, x.ChannelId }).IsUnique().HasFilter("\"ChannelKind\" = 'Telegram'");
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailAccountSettingsEntity>(entity =>
        {
            entity.ToTable("EmailAccounts");
            entity.HasKey(x => x.AccountId);
            entity.Property(x => x.AccountId).HasMaxLength(128);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.ImapHost).IsRequired().HasMaxLength(256);
            entity.Property(x => x.ImapUsername).IsRequired().HasMaxLength(256);
            entity.Property(x => x.SmtpHost).IsRequired().HasMaxLength(256);
            entity.Property(x => x.SmtpUsername).IsRequired().HasMaxLength(256);
            entity.Property(x => x.SmtpSecurity).IsRequired().HasMaxLength(32);
            entity.Property(x => x.FromAddress).IsRequired().HasMaxLength(256);
            entity.Property(x => x.OwnerUserId).HasMaxLength(64);
            entity.HasIndex(x => x.OwnerUserId);
        });

        modelBuilder.Entity<AgentEmailBindingExtrasEntity>(entity =>
        {
            entity.ToTable("AgentEmailBindingExtras");
            entity.HasKey(x => x.AgentId);
            entity.Property(x => x.AgentId).HasMaxLength(128);
            entity.Property(x => x.Folder).IsRequired().HasMaxLength(128);
            entity.Property(x => x.LastSeenImapUid).HasConversion<long?>();
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailAccountPollingStateEntity>(entity =>
        {
            entity.ToTable("EmailAccountPollingStates");
            entity.HasKey(x => x.AccountId);
            entity.Property(x => x.AccountId).HasMaxLength(128);
            entity.Property(x => x.Folder).IsRequired().HasMaxLength(128);
            entity.Property(x => x.LastSeenImapUid).HasConversion<long?>();
            entity.HasOne<EmailAccountSettingsEntity>()
                .WithMany()
                .HasForeignKey(x => x.AccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailRoutingRuleEntity>(entity =>
        {
            entity.ToTable("EmailRoutingRules");
            entity.HasKey(x => x.RuleId);
            entity.Property(x => x.RuleId).HasMaxLength(64);
            entity.Property(x => x.AccountId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.TargetAgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.MatchFolder).HasMaxLength(128);
            entity.Property(x => x.MatchFromContains).HasMaxLength(512);
            entity.Property(x => x.MatchToContains).HasMaxLength(512);
            entity.Property(x => x.MatchSubjectContains).HasMaxLength(512);
            entity.HasIndex(x => new { x.AccountId, x.Priority });
            entity.HasIndex(x => x.TargetAgentId);
            entity.HasOne<EmailAccountSettingsEntity>()
                .WithMany()
                .HasForeignKey(x => x.AccountId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.TargetAgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<JobEntity>(entity =>
        {
            entity.ToTable("Jobs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AgentId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.JobId).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Name).IsRequired().HasMaxLength(256);
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.Schedule).IsRequired().HasMaxLength(128);
            entity.Property(x => x.Message).IsRequired();
            entity.Property(x => x.TimeZone).HasMaxLength(128);
            entity.Property(x => x.CreatorUserId).HasMaxLength(64);
            entity.Property(x => x.ExecutionMode).IsRequired().HasMaxLength(32);
            entity.Property(x => x.DelegationTemplateId).HasMaxLength(128);
            entity.HasIndex(x => new { x.AgentId, x.JobId }).IsUnique();
            entity.HasIndex(x => x.CreatorUserId);
            entity.HasIndex(x => x.DelegationTemplateId);
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

            modelBuilder.Entity<UserAgentAssignmentEntity>(entity =>
            {
                entity.ToTable("UserAgentAssignments");
                entity.HasKey(x => new { x.UserId, x.AgentId });
                entity.Property(x => x.UserId).HasMaxLength(64);
                entity.Property(x => x.AgentId).HasMaxLength(128);
                entity.HasIndex(x => x.AgentId);
                entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
            });

        modelBuilder.Entity<UserAgentMemoryDocumentEntity>(entity =>
        {
            entity.ToTable("UserAgentMemoryDocuments");
            entity.HasKey(x => new { x.UserId, x.AgentId });
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.AgentId).HasMaxLength(128);
            entity.Property(x => x.ContentFormat).IsRequired().HasMaxLength(64);
            entity.Property(x => x.ContentText).IsRequired();
            entity.Property(x => x.ETag).IsRequired().HasMaxLength(128);
            entity.HasIndex(x => x.AgentId);
            entity.HasOne<AgentEntity>()
                .WithMany()
                .HasForeignKey(x => x.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserVaultProfileEntity>(entity =>
        {
            entity.ToTable("UserVaultProfiles");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.AccessMode).IsRequired().HasMaxLength(32);
            entity.Property(x => x.InstructionsMarkdown).IsRequired();
            entity.Property(x => x.DefaultInboxFolder).HasMaxLength(512);
            entity.Property(x => x.TemplatesFolder).HasMaxLength(512);
            entity.Property(x => x.AllowedWriteFoldersJson).IsRequired();
            entity.Property(x => x.DeniedFoldersJson).IsRequired();
            entity.Property(x => x.LinkStyle).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ConflictPolicy).IsRequired().HasMaxLength(32);
        });

        modelBuilder.Entity<UserWorkspaceProfileEntity>(entity =>
        {
            entity.ToTable("UserWorkspaceProfiles");
            entity.HasKey(x => new { x.UserId, x.WorkspaceId });
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.WorkspaceId).HasMaxLength(128);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.DisplayNameNormalized).IsRequired().HasMaxLength(256);
            entity.Property(x => x.IsRuntimePersonalVault).IsRequired();
            entity.Property(x => x.AccessMode).IsRequired().HasMaxLength(32);
            entity.Property(x => x.AgentAccessMode).HasMaxLength(32);
            entity.Property(x => x.InstructionsMarkdown).IsRequired();
            entity.Property(x => x.DefaultInboxFolder).HasMaxLength(512);
            entity.Property(x => x.TemplatesFolder).HasMaxLength(512);
            entity.Property(x => x.AllowedWriteFoldersJson).IsRequired();
            entity.Property(x => x.DeniedFoldersJson).IsRequired();
            entity.Property(x => x.LinkStyle).IsRequired().HasMaxLength(32);
            entity.Property(x => x.ConflictPolicy).IsRequired().HasMaxLength(32);
            entity.HasIndex(x => new { x.UserId, x.DisplayNameNormalized }).IsUnique();
        });

        modelBuilder.Entity<SkillEntity>(entity =>
        {
            entity.ToTable("Skills");
            entity.HasKey(x => x.Name);
            entity.Property(x => x.Name).HasMaxLength(256);
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.Markdown).IsRequired();
            entity.Property(x => x.OwnerAgentId).HasMaxLength(128);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128);
            entity.Property(x => x.ShortName).HasMaxLength(128);
            entity.Property(x => x.SynonymsJson).IsRequired();
            entity.Property(x => x.Availability).IsRequired().HasMaxLength(32);
            entity.Property(x => x.Editability).IsRequired().HasMaxLength(32);
            entity.Property(x => x.AgentAllowance).IsRequired().HasMaxLength(32);
            entity.Property(x => x.SkillType).IsRequired().HasMaxLength(32);
            entity.HasIndex(x => x.OwnerUserId);
        });

        modelBuilder.Entity<ToolEntity>(entity =>
        {
            entity.ToTable("Tools");
            entity.HasKey(x => x.Name);
            entity.Property(x => x.Name).HasMaxLength(256);
            entity.Property(x => x.DefinitionJson).IsRequired();
        });

        modelBuilder.Entity<ExternalToolRuntimeConfigEntity>(entity =>
        {
            entity.ToTable("ExternalToolRuntimeConfigs");
            entity.HasKey(x => x.ToolName);
            entity.Property(x => x.ToolName).HasMaxLength(256);
            entity.Property(x => x.ValuesJson).IsRequired();
        });

        modelBuilder.Entity<McpServerEntity>(entity =>
        {
            entity.ToTable("McpServers");
            entity.HasKey(x => x.ServerId);
            entity.Property(x => x.ServerId).HasMaxLength(128);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.Transport).IsRequired().HasMaxLength(32);
            entity.Property(x => x.Command).HasMaxLength(2048);
            entity.Property(x => x.Url).HasMaxLength(2048);
            entity.Property(x => x.ArgumentsJson).IsRequired();
            entity.Property(x => x.EnvironmentVariablesJson).IsRequired();
            entity.Property(x => x.SecretValuesCiphertext);
            entity.Property(x => x.LegacyConfigurationQuarantineCiphertext);
            entity.Property(x => x.ToolsJson).IsRequired().HasDefaultValue("[]");
            entity.Property(x => x.UpdatedAt).IsConcurrencyToken();
        });

        modelBuilder.Entity<MonitoringSettingsEntity>(entity =>
        {
            entity.ToTable("MonitoringSettings");
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(128);
            entity.Property(x => x.ThresholdsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(x => x.ServiceOverridesJson).IsRequired().HasColumnType("jsonb");
        });

        modelBuilder.Entity<SettingsSecurityAuditOutboxEntity>(entity =>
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

        modelBuilder.Entity<SettingsUserErasureTombstoneEntity>(entity =>
        {
            entity.ToTable("UserErasureTombstones");
            entity.HasKey(x => x.UserIdHash);
            entity.Property(x => x.UserIdHash).HasMaxLength(64);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
        => SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    private void AddSecurityAuditEvents()
    {
        var changes = ChangeTracker.Entries()
            .Where(entry => entry.Entity is not SettingsSecurityAuditOutboxEntity
                && entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && IsCriticalSettingsType(entry.Entity.GetType()))
            .Select(entry => $"{entry.State}:{entry.Entity.GetType().Name}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        if (changes.Length == 0) return;

        var now = DateTimeOffset.UtcNow;
        foreach (var change in changes)
        {
            SecurityAuditOutbox.Add(new SettingsSecurityAuditOutboxEntity
            {
                EventId = Guid.NewGuid().ToString("N"),
                Scope = "settings",
                Action = "CriticalSettingsMutation",
                Status = "success",
                Details = change,
                CreatedAt = now,
                NextAttemptAt = now
            });
        }
    }

    private static bool IsCriticalSettingsType(Type type) => type.Name is
        nameof(DataProtectionKey) or
        nameof(WorkspaceSettingsEntity) or
        nameof(AgentEntity) or
        nameof(ProviderSettingsEntity) or
        nameof(WebSearchSettingsEntity) or
        nameof(TelegramChannelSettingsEntity) or
        nameof(EmailAccountSettingsEntity) or
        nameof(AgentChannelBindingEntity) or
        nameof(EmailRoutingRuleEntity) or
        nameof(SkillEntity) or
        nameof(ToolEntity) or
        nameof(ExternalToolRuntimeConfigEntity) or
        nameof(McpServerEntity) or
        nameof(MonitoringSettingsEntity);
}

public sealed class SettingsSecurityAuditOutboxEntity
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

public sealed class SettingsUserErasureTombstoneEntity
{
    public string UserIdHash { get; set; } = string.Empty;
    public DateTimeOffset ErasedAt { get; set; }
}

public sealed class MonitoringSettingsEntity
{
    public string Key { get; set; } = "default";
    public bool Enabled { get; set; } = true;
    public int CollectionIntervalSeconds { get; set; } = 60;
    public string ThresholdsJson { get; set; } = "{}";
    public string ServiceOverridesJson { get; set; } = "{}";
    public int BreachSampleCount { get; set; } = 3;
    public int RecoverySampleCount { get; set; } = 3;
    public double HysteresisPercentagePoints { get; set; } = 5;
    public int RestartCount { get; set; } = 3;
    public int RestartWindowMinutes { get; set; } = 10;
    public int NotificationCooldownMinutes { get; set; } = 30;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WorkspaceSettingsEntity
{
    public string Key { get; set; } = string.Empty;
    public string GlobalInstructions { get; set; } = string.Empty;
    public bool ChatHistoryWarningEnabled { get; set; } = true;
    public int ChatHistoryWarningInputTokenThreshold { get; set; } = 80000;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AgentEntity
{
    public string AgentId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? SecondaryProvider { get; set; }
    public string? SecondaryModel { get; set; }
    public string Kind { get; set; } = AgentKind.UserAgent.ToString();
    public DateTimeOffset UpdatedAt { get; set; }
    public int? MaxToolIterations { get; set; }
    public string ToolAllowlistJson { get; set; } = "[]";
    public string SkillAllowlistJson { get; set; } = "[]";
    public string DelegationAllowlistJson { get; set; } = "[]";
    public string AllowedToolRiskLevelsJson { get; set; } = "[]";
    /// <summary>Nullable = system/shared agent visible to all users.</summary>
    public string? OwnerUserId { get; set; }
}

public sealed class AgentAvatarEntity
{
    public string AgentId { get; set; } = string.Empty;
    public string ContentType { get; set; } = "image/png";
    public byte[] Content { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AgentDocumentEntity
{
    public int Id { get; set; }
    public string AgentId { get; set; } = string.Empty;
    public string DocumentType { get; set; } = string.Empty;
    public string ContentFormat { get; set; } = string.Empty;
    public string ContentText { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }
    public string ETag { get; set; } = string.Empty;
}

public sealed class ProviderSettingsEntity
{
    public string ImportedPricingJson { get; set; } = "[]";
    public string CurrencyCode { get; set; } = "USD";
    public string Provider { get; set; } = string.Empty;
    public string? ApiKeyCiphertext { get; set; }
    public string AvailableModelsJson { get; set; } = "[]";
    public string EnabledModelsJson { get; set; } = "[]";
    public string ModelPricingJson { get; set; } = "[]";
    public string? BaseUrl { get; set; }
    public decimal? MonthlyMoneyCap { get; set; }
    public long? MonthlyTokenCap { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WebSearchSettingsEntity
{
    public string Key { get; set; } = "default";
    public string Provider { get; set; } = nameof(WebSearchProviderKind.Disabled);
    public string? TavilyApiKeyCiphertext { get; set; }
    public string? ExternalToolName { get; set; }
    public string SearchDepth { get; set; } = "basic";
    public int MaxResults { get; set; } = 5;
    public bool IncludeAnswer { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class TelegramChannelSettingsEntity
{
    public string ChannelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string? BotTokenCiphertext { get; set; }
    public bool PollingEnabled { get; set; }
    public string? ParseMode { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class TelegramChannelAllowedUserEntity
{
    public string ChannelId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public long ChatId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AgentChannelBindingEntity
{
    public int Id { get; set; }
    public string AgentId { get; set; } = string.Empty;
    public string ChannelKind { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class JobEntity
{
    public int Id { get; set; }
    public string AgentId { get; set; } = string.Empty;
    public string JobId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Schedule { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string? TimeZone { get; set; }
    public string? CreatorUserId { get; set; }
    public string ExecutionMode { get; set; } = JobExecutionMode.Message.ToString();
    public string? DelegationTemplateId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class UserAgentAssignmentEntity
{
    public string UserId { get; set; } = string.Empty;
    public string AgentId { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Per-(user, agent) memory document. Bound to the user-agent assignment; cascade-deleted with the agent
/// (and rows are explicitly cleaned up when the assignment is revoked).
/// </summary>
public sealed class UserAgentMemoryDocumentEntity
{
    public string UserId { get; set; } = string.Empty;
    public string AgentId { get; set; } = string.Empty;
    public string ContentFormat { get; set; } = "markdown";
    public string ContentText { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }
    public string ETag { get; set; } = string.Empty;
}

public sealed class UserVaultProfileEntity
{
    public string UserId { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string AccessMode { get; set; } = "readOnly";
    public string InstructionsMarkdown { get; set; } = string.Empty;
    public string? DefaultInboxFolder { get; set; }
    public string? TemplatesFolder { get; set; }
    public string AllowedWriteFoldersJson { get; set; } = "[]";
    public string DeniedFoldersJson { get; set; } = "[]";
    public string LinkStyle { get; set; } = "wikilink";
    public string ConflictPolicy { get; set; } = "append";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class UserWorkspaceProfileEntity
{
    public string UserId { get; set; } = string.Empty;
    public string WorkspaceId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DisplayNameNormalized { get; set; } = string.Empty;
    public bool IsRuntimePersonalVault { get; set; }
    public bool Enabled { get; set; }
    public string? AgentAccessMode { get; set; }
    public string AccessMode { get; set; } = "readWrite";
    public string InstructionsMarkdown { get; set; } = string.Empty;
    public string? DefaultInboxFolder { get; set; }
    public string? TemplatesFolder { get; set; }
    public string AllowedWriteFoldersJson { get; set; } = "[]";
    public string DeniedFoldersJson { get; set; } = "[]";
    public string LinkStyle { get; set; } = "wikilink";
    public string ConflictPolicy { get; set; } = "append";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SkillEntity
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Markdown { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
    public string? OwnerAgentId { get; set; }
    public string? OwnerUserId { get; set; }
    public string? ShortName { get; set; }
    public string SynonymsJson { get; set; } = "[]";
    public string Availability { get; set; } = SkillAvailability.User.ToString();
    public string Editability { get; set; } = SkillEditability.User.ToString();
    public string AgentAllowance { get; set; } = SkillAgentAllowance.AlwaysAllowed.ToString();
    public string SkillType { get; set; } = OpenParrot.Shared.Contracts.SkillType.AgentSkill.ToString();
}

public sealed class ToolEntity
{
    public string Name { get; set; } = string.Empty;
    public string DefinitionJson { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ExternalToolRuntimeConfigEntity
{
    public string ToolName { get; set; } = string.Empty;
    public string ValuesJson { get; set; } = "{}";
    public string? SecretValuesCiphertext { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class McpServerEntity
{
    public string ToolsJson { get; set; } = "[]";
    public string ServerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string Transport { get; set; } = "stdio";
    public string? Command { get; set; }
    public string ArgumentsJson { get; set; } = "[]";
    public string? Url { get; set; }
    public string EnvironmentVariablesJson { get; set; } = "{}";
    public string? SecretValuesCiphertext { get; set; }
    public string? LegacyConfigurationQuarantineCiphertext { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class EmailAccountSettingsEntity
{
    public string AccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string ImapHost { get; set; } = string.Empty;
    public int ImapPort { get; set; } = 993;
    public bool ImapUseSsl { get; set; } = true;
    public string ImapUsername { get; set; } = string.Empty;
    public string? ImapPasswordCiphertext { get; set; }
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public string SmtpSecurity { get; set; } = "StartTls";
    public string SmtpUsername { get; set; } = string.Empty;
    public string? SmtpPasswordCiphertext { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string? OwnerUserId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AgentEmailBindingExtrasEntity
{
    public string AgentId { get; set; } = string.Empty;
    public int PollingIntervalSeconds { get; set; } = 300;
    public string Folder { get; set; } = "INBOX";
    public uint? LastSeenImapUid { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class EmailAccountPollingStateEntity
{
    public string AccountId { get; set; } = string.Empty;
    public string Folder { get; set; } = "INBOX";
    public int PollingIntervalSeconds { get; set; } = 300;
    public uint? LastSeenImapUid { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class EmailRoutingRuleEntity
{
    public string RuleId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public int Priority { get; set; } = 100;
    public string? MatchFolder { get; set; }
    public string? MatchFromContains { get; set; }
    public string? MatchToContains { get; set; }
    public string? MatchSubjectContains { get; set; }
    public string TargetAgentId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class UserLocalizationEntity
{
    public required string UserId { get; set; }
    public required string PreferencesJson { get; set; }
}

public sealed class BillingCurrencyEntity
{
    public int Id { get; set; } = 1;
    public string CurrencyCode { get; set; } = "USD";
    public bool Locked { get; set; }
    public bool SelectionInitialized { get; set; }
}
