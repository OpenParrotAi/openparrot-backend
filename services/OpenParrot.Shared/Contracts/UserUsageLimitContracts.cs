namespace OpenParrot.Shared.Contracts;

public enum UserUsageLimitKind
{
    Unlimited,
    Tokens,
    Money
}

public enum UserUsageLimitState
{
    Unlimited,
    Normal,
    Warning,
    Exceeded
}

public sealed record UserUsageLimitUpsert(
    UserUsageLimitKind Kind,
    long? TokenLimit = null,
    decimal? MoneyLimit = null
)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record UserUsageLimitStatus(
    string UserId,
    UserUsageLimitKind Kind,
    long? TokenLimit,
    decimal? MoneyLimit,
    DateTimeOffset PeriodStartUtc,
    DateTimeOffset PeriodEndUtc,
    DateTimeOffset NextAutomaticResetUtc,
    DateTimeOffset? LastManualResetAt,
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    decimal EstimatedCost,
    long? RemainingTokens,
    decimal? RemainingAmount,
    decimal? UsageRatio,
    UserUsageLimitState State,
    bool HasPartialCost
)
{
    public string CurrencyCode { get; init; } = "USD";
}
