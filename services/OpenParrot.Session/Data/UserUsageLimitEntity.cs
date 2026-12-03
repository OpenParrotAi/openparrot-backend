namespace OpenParrot.Session.Data;

public sealed class UserUsageLimitEntity
{
    public string CurrencyCode { get; set; } = "USD";
    public required string UserId { get; set; }
    public int Kind { get; set; }
    public long? TokenLimit { get; set; }
    public decimal? MoneyLimit { get; set; }
    public DateTimeOffset? LastManualResetAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
