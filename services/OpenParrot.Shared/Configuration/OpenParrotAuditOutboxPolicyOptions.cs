using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Configuration;

public sealed record OpenParrotAuditOutboxPolicyOptions(
    int RelayIntervalSeconds,
    int BatchSize,
    int RetryBaseSeconds,
    int RetryMaximumSeconds,
    int MaximumAttempts,
    int DeadLetterRetentionDays,
    int WarningAgeSeconds,
    int UnhealthyAgeSeconds,
    int MaximumRows,
    long MaximumBytes)
{
    public static OpenParrotAuditOutboxPolicyOptions Load(IConfiguration configuration)
    {
        const string prefix = "OpenParrot:Audit:Outbox";
        var policy = new OpenParrotAuditOutboxPolicyOptions(
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:RelayIntervalSeconds", 1, 3_600),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:BatchSize", 1, 10_000),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:RetryBaseSeconds", 1, 3_600),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:RetryMaximumSeconds", 1, 86_400),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:MaximumAttempts", 1, 10_000),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:DeadLetterRetentionDays", 1, 3_650),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:WarningAgeSeconds", 1, 86_400),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:UnhealthyAgeSeconds", 2, 604_800),
            OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:MaximumRows", 1, 10_000_000),
            OpenParrotPolicyConfiguration.RequiredInt64(configuration, $"{prefix}:MaximumBytes", 1));
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{prefix}:RetryBaseSeconds", policy.RetryBaseSeconds,
            $"{prefix}:RetryMaximumSeconds", policy.RetryMaximumSeconds);
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{prefix}:WarningAgeSeconds", policy.WarningAgeSeconds,
            $"{prefix}:UnhealthyAgeSeconds", policy.UnhealthyAgeSeconds);
        return policy;
    }
}

public static class OpenParrotAuditOutboxHealth
{
    public static string Evaluate(long pendingRows, long estimatedBytes, long oldestAgeSeconds, OpenParrotAuditOutboxPolicyOptions policy)
    {
        if (pendingRows > policy.MaximumRows || estimatedBytes > policy.MaximumBytes || oldestAgeSeconds >= policy.UnhealthyAgeSeconds)
            return "unhealthy";
        return oldestAgeSeconds >= policy.WarningAgeSeconds ? "warning" : "healthy";
    }
}
