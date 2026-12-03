using OpenParrot.Shared.Configuration;

namespace OpenParrot.Session.Services;

public sealed class SessionPolicyOptions
{
    public SessionPolicyOptions(IConfiguration configuration)
    {
        const string query = "OpenParrot:Session:QueryLimits";
        DefaultPageSize = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{query}:DefaultPageSize", 1, 10_000);
        MaximumPageSize = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{query}:MaximumPageSize", 1, 10_000);
        MaximumStatisticsRangeDays = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{query}:MaximumStatisticsRangeDays", 1, 730);
        OpenParrotPolicyConfiguration.RequireLessThanOrEqual($"{query}:DefaultPageSize", DefaultPageSize, $"{query}:MaximumPageSize", MaximumPageSize);

        const string usage = "OpenParrot:Session:UsageValidation";
        MaximumInputTokens = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:MaximumInputTokens", 1);
        MaximumOutputTokens = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:MaximumOutputTokens", 1);
        MaximumEstimatedCost = RequiredDecimal(configuration, configuration[$"{usage}:MaximumEstimatedCost"] is null ? $"{usage}:MaximumEstimatedCostUsd" : $"{usage}:MaximumEstimatedCost", 0.01m, 1_000_000m);
        MaximumUsageIdLength = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:MaximumUsageIdLength", 16, 256);
        MaximumProviderLength = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:MaximumProviderLength", 1, 256);
        MaximumModelLength = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:MaximumModelLength", 1, 512);
        OccurrencePastAllowanceMinutes = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:OccurrencePastAllowanceMinutes", 1, 10_080);
        OccurrenceFutureAllowanceMinutes = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{usage}:OccurrenceFutureAllowanceMinutes", 1, 1_440);

        const string retention = "OpenParrot:Retention:Session";
        TerminalContentDays = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:TerminalContentDays", 1, 3_650);
        ResolvedStateDays = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:ResolvedStateDays", 1, 3_650);
        AuditDays = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:AuditDays", 1, 3_650);
        UsageDays = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:UsageDays", 1, 3_650);
        MonitoringHours = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:MonitoringHours", 1, 8_760);
        CleanupIntervalSeconds = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:CleanupIntervalSeconds", 1, 604_800);
        CleanupBatchSize = OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{retention}:CleanupBatchSize", 1, 100_000);
    }

    public int DefaultPageSize { get; }
    public int MaximumPageSize { get; }
    public int MaximumStatisticsRangeDays { get; }
    public int MaximumInputTokens { get; }
    public int MaximumOutputTokens { get; }
    public decimal MaximumEstimatedCost { get; }
    public int MaximumUsageIdLength { get; }
    public int MaximumProviderLength { get; }
    public int MaximumModelLength { get; }
    public int OccurrencePastAllowanceMinutes { get; }
    public int OccurrenceFutureAllowanceMinutes { get; }
    public int TerminalContentDays { get; }
    public int ResolvedStateDays { get; }
    public int AuditDays { get; }
    public int UsageDays { get; }
    public int MonitoringHours { get; }
    public int CleanupIntervalSeconds { get; }
    public int CleanupBatchSize { get; }

    private static decimal RequiredDecimal(IConfiguration configuration, string key, decimal minimum, decimal maximum)
    {
        var raw = configuration[key];
        if (!decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value))
            throw new InvalidOperationException($"{key} must be explicitly configured as a decimal number.");
        if (value < minimum || value > maximum)
            throw new InvalidOperationException($"{key} must be between {minimum} and {maximum}.");
        return value;
    }
}
