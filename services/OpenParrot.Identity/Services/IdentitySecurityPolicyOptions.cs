using OpenParrot.Shared.Configuration;

namespace OpenParrot.Identity.Services;

public sealed record AccessTokenSecurityPolicyOptions(
    int IntrospectionTimeoutSeconds,
    int RevocationCleanupIntervalMinutes,
    int RevocationCleanupBatchSize,
    int RetryCount,
    int RetryDelayMilliseconds);

public sealed record RefreshTokenPolicyOptions(
    int MaximumTokenLength,
    int RetentionDays,
    int CleanupIntervalMinutes,
    int CleanupBatchSize,
    int CommandTimeoutSeconds);

public sealed record UserErasurePolicyOptions(
    int CompletionSlaHours,
    int RetryIntervalSeconds,
    int MaximumAttempts,
    int BatchSize);

public sealed record PersonalVaultProvisioningPolicyOptions(
    int PollIntervalSeconds,
    int RetryBaseSeconds,
    int RetryMaximumSeconds,
    int RequestTimeoutSeconds,
    int LeaseSeconds,
    int BatchSize);

public sealed record AuditOutboxPolicyOptions(
    int RelayIntervalSeconds,
    int BatchSize,
    int RetryBaseSeconds,
    int RetryMaximumSeconds,
    int MaximumAttempts,
    int DeadLetterRetentionDays,
    int WarningAgeSeconds,
    int UnhealthyAgeSeconds,
    int MaximumRows,
    long MaximumBytes);

public sealed record IdentitySecurityPolicyOptions(
    AccessTokenSecurityPolicyOptions AccessTokens,
    RefreshTokenPolicyOptions RefreshTokens,
    UserErasurePolicyOptions Erasure,
    PersonalVaultProvisioningPolicyOptions PersonalVaultProvisioning,
    AuditOutboxPolicyOptions AuditOutbox,
    int SecurityCleanupIntervalMinutes,
    int PasswordResetRetentionHours)
{
    public static IdentitySecurityPolicyOptions Load(IConfiguration configuration)
    {
        const string access = "OpenParrot:Identity:AccessTokenSecurity";
        const string refresh = "OpenParrot:Identity:RefreshToken";
        const string erasure = "OpenParrot:Identity:Erasure";
        const string personalVault = "OpenParrot:Identity:PersonalVaultProvisioning";
        const string audit = "OpenParrot:Audit:Outbox";
        var policy = new IdentitySecurityPolicyOptions(
            new AccessTokenSecurityPolicyOptions(
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{access}:IntrospectionTimeoutSeconds", 1, 30),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{access}:RevocationCleanupIntervalMinutes", 1, 1_440),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{access}:RevocationCleanupBatchSize", 1, 100_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{access}:RetryCount", 1, 10),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{access}:RetryDelayMilliseconds", 1, 30_000)),
            new RefreshTokenPolicyOptions(
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{refresh}:MaximumTokenLength", 32, 4_096),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{refresh}:RetentionDays", 1, 3_650),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{refresh}:CleanupIntervalMinutes", 1, 1_440),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{refresh}:CleanupBatchSize", 1, 100_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{refresh}:CommandTimeoutSeconds", 1, 300)),
            new UserErasurePolicyOptions(
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{erasure}:CompletionSlaHours", 1, 168),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{erasure}:RetryIntervalSeconds", 1, 86_400),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{erasure}:MaximumAttempts", 1, 10_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{erasure}:BatchSize", 1, 10_000)),
            new PersonalVaultProvisioningPolicyOptions(
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{personalVault}:PollIntervalSeconds", 1, 3_600),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{personalVault}:RetryBaseSeconds", 1, 3_600),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{personalVault}:RetryMaximumSeconds", 1, 86_400),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{personalVault}:RequestTimeoutSeconds", 1, 300),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{personalVault}:LeaseSeconds", 2, 3_600),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{personalVault}:BatchSize", 1, 10_000)),
            new AuditOutboxPolicyOptions(
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:RelayIntervalSeconds", 1, 3_600),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:BatchSize", 1, 10_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:RetryBaseSeconds", 1, 3_600),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:RetryMaximumSeconds", 1, 86_400),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:MaximumAttempts", 1, 10_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:DeadLetterRetentionDays", 1, 3_650),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:WarningAgeSeconds", 1, 86_400),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:UnhealthyAgeSeconds", 2, 604_800),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{audit}:MaximumRows", 1, 10_000_000),
                OpenParrotPolicyConfiguration.RequiredInt64(configuration, $"{audit}:MaximumBytes", 1)),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, "OpenParrot:Identity:SecurityCleanup:IntervalMinutes", 1, 1_440),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, "OpenParrot:Identity:PasswordReset:RetentionHours", 1, 168));
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{audit}:RetryBaseSeconds", policy.AuditOutbox.RetryBaseSeconds,
            $"{audit}:RetryMaximumSeconds", policy.AuditOutbox.RetryMaximumSeconds);
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{personalVault}:RetryBaseSeconds", policy.PersonalVaultProvisioning.RetryBaseSeconds,
            $"{personalVault}:RetryMaximumSeconds", policy.PersonalVaultProvisioning.RetryMaximumSeconds);
        OpenParrotPolicyConfiguration.RequireStrictlyIncreasing(
            ($"{personalVault}:RequestTimeoutSeconds", policy.PersonalVaultProvisioning.RequestTimeoutSeconds),
            ($"{personalVault}:LeaseSeconds", policy.PersonalVaultProvisioning.LeaseSeconds));
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{audit}:WarningAgeSeconds", policy.AuditOutbox.WarningAgeSeconds,
            $"{audit}:UnhealthyAgeSeconds", policy.AuditOutbox.UnhealthyAgeSeconds);
        return policy;
    }
}
