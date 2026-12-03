namespace OpenParrot.Session.Data;

public sealed class UsageRecordEntity
{
    public string CurrencyCode { get; set; } = "USD";
    public long Id { get; set; }
    public required string UsageId { get; set; }
    public string? ChatSessionId { get; set; }
    public required string RunId { get; set; }
    public string? StepId { get; set; }
    public required string AgentId { get; set; }
    public string? UserId { get; set; }
    public int Channel { get; set; }
    public required string Provider { get; set; }
    public required string Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public decimal? EstimatedCost { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string? JobId { get; set; }
    public string? CorrelationId { get; set; }
}
