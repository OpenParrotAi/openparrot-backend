using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace OpenParrot.Identity.Data;

public sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options) : DbContext(options)
{
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<UserAvatarEntity> UserAvatars => Set<UserAvatarEntity>();
    public DbSet<RefreshTokenEntity> RefreshTokens => Set<RefreshTokenEntity>();
    public DbSet<PasswordResetTokenEntity> PasswordResetTokens => Set<PasswordResetTokenEntity>();
    public DbSet<AuthRateLimitBucketEntity> AuthRateLimitBuckets => Set<AuthRateLimitBucketEntity>();
    public DbSet<AccessTokenRevocationEntity> AccessTokenRevocations => Set<AccessTokenRevocationEntity>();
    public DbSet<UserErasureJobEntity> UserErasureJobs => Set<UserErasureJobEntity>();
    public DbSet<PersonalVaultProvisioningJobEntity> PersonalVaultProvisioningJobs => Set<PersonalVaultProvisioningJobEntity>();
    public DbSet<SecurityAuditOutboxEntity> SecurityAuditOutbox => Set<SecurityAuditOutboxEntity>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
        => SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => SaveChangesAsync(true, cancellationToken);

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        AddPersonalVaultProvisioningJobs();
        if (!Database.IsRelational()) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        await using var ownedTransaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken) : null;
        var transaction = Database.CurrentTransaction!.GetDbTransaction();
        var entries = ChangeTracker.Entries().Where(x => x.Entity is not UserErasureJobEntity && x.State is EntityState.Added or EntityState.Modified).ToArray();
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
            if (entry.Entity is SecurityAuditOutboxEntity)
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
        modelBuilder.Entity<UserEntity>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.Email).IsRequired().HasMaxLength(256);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(256);
            entity.Property(x => x.PasswordHash).IsRequired();
            entity.Property(x => x.Role).IsRequired().HasMaxLength(32);
            entity.HasIndex(x => x.Email).IsUnique();
        });

        modelBuilder.Entity<RefreshTokenEntity>(entity =>
        {
            entity.ToTable("RefreshTokens");
            entity.HasKey(x => x.TokenHash);
            entity.Property(x => x.TokenHash).HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.SessionId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.ParentTokenHash).HasMaxLength(128);
            entity.Property(x => x.ReplacedByTokenHash).HasMaxLength(128);
            entity.Property(x => x.DeviceName).HasMaxLength(256);
            entity.Property(x => x.SessionPolicy).IsRequired().HasMaxLength(32);
            entity.Property(x => x.RevocationReason).HasMaxLength(64);
            entity.HasIndex(x => x.UserId);
            entity.HasIndex(x => x.SessionId);
            entity.HasIndex(x => new { x.UserId, x.SessionId });
        });

        modelBuilder.Entity<UserAvatarEntity>(entity =>
        {
            entity.ToTable("UserAvatars");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.ContentType).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Content).IsRequired();
            entity.HasOne<UserEntity>()
                .WithOne()
                .HasForeignKey<UserAvatarEntity>(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PasswordResetTokenEntity>(entity =>
        {
            entity.ToTable("PasswordResetTokens");
            entity.HasKey(x => x.TokenHash);
            entity.Property(x => x.TokenHash).HasMaxLength(128);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(64);
            entity.Property(x => x.Note).HasMaxLength(256);
            entity.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<AuthRateLimitBucketEntity>(entity =>
        {
            entity.ToTable("AuthRateLimitBuckets");
            entity.HasKey(x => new { x.PolicyName, x.PartitionHash, x.WindowKind, x.WindowStartedAt });
            entity.Property(x => x.PolicyName).HasMaxLength(64);
            entity.Property(x => x.PartitionHash).HasMaxLength(64);
            entity.Property(x => x.WindowKind).HasMaxLength(16);
            entity.HasIndex(x => x.WindowEndsAt);
        });

        modelBuilder.Entity<AccessTokenRevocationEntity>(entity =>
        {
            entity.ToTable("AccessTokenRevocations");
            entity.HasKey(x => x.Jti);
            entity.Property(x => x.Jti).HasMaxLength(64);
            entity.Property(x => x.UserId).IsRequired().HasMaxLength(64);
            entity.HasIndex(x => x.ExpiresAt);
            entity.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<UserErasureJobEntity>(entity =>
        {
            entity.ToTable("UserErasureJobs");
            entity.HasKey(x => x.JobId);
            entity.Property(x => x.JobId).HasMaxLength(64);
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.Pseudonym).HasMaxLength(64);
            entity.Property(x => x.Status).IsRequired().HasMaxLength(32);
            entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            entity.Property(x => x.LeaseId).HasMaxLength(64);
            entity.HasIndex(x => x.UserId).IsUnique();
            entity.HasIndex(x => new { x.Status, x.NextAttemptAt, x.LeaseExpiresAt });
            entity.HasIndex(x => x.DeadlineAt);
        });

        modelBuilder.Entity<PersonalVaultProvisioningJobEntity>(entity =>
        {
            entity.ToTable("PersonalVaultProvisioningJobs");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.WorkspaceId).IsRequired().HasMaxLength(36);
            entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            entity.Property(x => x.LeaseId).HasMaxLength(64);
            entity.HasIndex(x => new { x.NextAttemptAt, x.LeaseExpiresAt });
            entity.HasOne<UserEntity>()
                .WithOne()
                .HasForeignKey<PersonalVaultProvisioningJobEntity>(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SecurityAuditOutboxEntity>(entity =>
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

    private void AddPersonalVaultProvisioningJobs()
    {
        var newUsers = ChangeTracker.Entries<UserEntity>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity)
            .ToArray();
        if (newUsers.Length == 0) return;

        var trackedUserIds = PersonalVaultProvisioningJobs.Local
            .Select(job => job.UserId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var user in newUsers)
        {
            if (!trackedUserIds.Add(user.UserId)) continue;
            var createdAt = user.CreatedAt == default ? DateTimeOffset.UtcNow : user.CreatedAt;
            PersonalVaultProvisioningJobs.Add(new PersonalVaultProvisioningJobEntity
            {
                UserId = user.UserId,
                WorkspaceId = Guid.NewGuid().ToString("D"),
                CreatedAt = createdAt,
                NextAttemptAt = createdAt
            });
        }
    }
}

public sealed class UserEntity
{
    public string UserId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Role { get; set; } = "User";
    public bool Disabled { get; set; }
    public long SecurityVersion { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class UserAvatarEntity
{
    public string UserId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public byte[] Content { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class RefreshTokenEntity
{
    public string TokenHash { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string? ParentTokenHash { get; set; }
    public string? ReplacedByTokenHash { get; set; }
    public string? DeviceName { get; set; }
    public string SessionPolicy { get; set; } = "Legacy";
    public DateTimeOffset? SessionStartedAt { get; set; }
    public DateTimeOffset? AbsoluteExpiresAt { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
    public DateTimeOffset? ReplayDetectedAt { get; set; }
}

public sealed class PasswordResetTokenEntity
{
    public string TokenHash { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
}

public sealed class AuthRateLimitBucketEntity
{
    public string PolicyName { get; set; } = string.Empty;
    public string PartitionHash { get; set; } = string.Empty;
    public string WindowKind { get; set; } = string.Empty;
    public DateTimeOffset WindowStartedAt { get; set; }
    public DateTimeOffset WindowEndsAt { get; set; }
    public long AttemptCount { get; set; }
}

public sealed class AccessTokenRevocationEntity
{
    public string Jti { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class UserErasureJobEntity
{
    public string JobId { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string? Pseudonym { get; set; }
    public string Status { get; set; } = "pending";
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? AutomaticStartAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public bool AttachmentsCollected { get; set; }
    public string[] AttachmentStorageKeys { get; set; } = [];
    public string[] OwnedAgentIds { get; set; } = [];
    public string[] OwnedJobIds { get; set; } = [];
    public DateTimeOffset DeadlineAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LeaseId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
}

public sealed class PersonalVaultProvisioningJobEntity
{
    public string UserId { get; set; } = string.Empty;
    public string WorkspaceId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LeaseId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
}

public sealed class SecurityAuditOutboxEntity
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
