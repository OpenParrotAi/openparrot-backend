namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Minimal record posted by Route after each completed LLM turn. Tokens or
/// cost may be null when a provider does not report usage.
/// </summary>
public sealed record UsageRecordSubmission(
    string RunId,
    string AgentId,
    string? UserId,
    ChannelKind Channel,
    string Provider,
    string Model,
    int? InputTokens,
    int? OutputTokens,
    decimal? EstimatedCost,
    DateTimeOffset OccurredAt,
    string? JobId = null,
    string? CorrelationId = null,
    string? StepId = null,
    string? UsageId = null)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record StatisticsOverview(
    DateTimeOffset From,
    DateTimeOffset To,
    int UserCount,
    int AgentCount,
    int TaskTotal,
    IReadOnlyDictionary<string, int> TasksByStatus,
    int JobCount,
    int JobsEnabled,
    int JobsDisabled,
    int RunTotal,
    IReadOnlyDictionary<string, int> RunsByStatus,
    long InputTokens,
    long OutputTokens,
    decimal EstimatedCost,
    int UsageRecordCount,
    int KnownCostRecordCount = 0,
    int ReestimatedCostRecordCount = 0,
    int UnavailableCostRecordCount = 0)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record StatisticsProviderUsage(
    string Provider,
    string Model,
    long InputTokens,
    long OutputTokens,
    decimal EstimatedCost,
    int RunCount,
    int RecordCount,
    DateTimeOffset? LastActivityAt,
    int KnownCostRecordCount = 0,
    int ReestimatedCostRecordCount = 0,
    int UnavailableCostRecordCount = 0)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record StatisticsAgentUsage(
    string AgentId,
    long InputTokens,
    long OutputTokens,
    decimal EstimatedCost,
    int RunCount,
    int RecordCount,
    DateTimeOffset? LastActivityAt,
    int KnownCostRecordCount = 0,
    int ReestimatedCostRecordCount = 0,
    int UnavailableCostRecordCount = 0)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record StatisticsUserUsage(
    string UserId,
    long InputTokens,
    long OutputTokens,
    decimal EstimatedCost,
    int RunCount,
    int RecordCount,
    DateTimeOffset? LastActivityAt,
    int KnownCostRecordCount = 0,
    int ReestimatedCostRecordCount = 0,
    int UnavailableCostRecordCount = 0)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record StatisticsTimePoint(
    DateTimeOffset Bucket,
    string Provider,
    long InputTokens,
    long OutputTokens,
    decimal EstimatedCost,
    int KnownCostRecordCount = 0,
    int ReestimatedCostRecordCount = 0,
    int UnavailableCostRecordCount = 0)
{
    public string CurrencyCode { get; init; } = "USD";
}

public enum ProviderBudgetSource
{
    None,
    Admin,
    Live
}

public sealed record StatisticsProviderBudget(
    string Provider,
    decimal? MonthlyMoneyCap,
    decimal SpentMonthToDate,
    decimal? RemainingAmount,
    ProviderBudgetSource CapSource,
    long? MonthlyTokenCap,
    long UsedMonthToDateTokens,
    long? RemainingTokens,
    ProviderBudgetSource TokenCapSource,
    ProviderBudgetSource BillingSource,
    decimal? ExternalAvailableAmount,
    decimal? ExternalTotalGrantedAmount,
    DateTimeOffset? LiveFetchedAt,
    string? LiveError,
    long InputTokens,
    long OutputTokens,
    int RecordCount,
    DateTimeOffset MonthStartUtc,
    int KnownCostRecordCount = 0,
    int ReestimatedCostRecordCount = 0,
    int UnavailableCostRecordCount = 0)
{
    public string CurrencyCode { get; init; } = "USD";
    public string ExternalCurrencyCode { get; init; } = "USD";
}
