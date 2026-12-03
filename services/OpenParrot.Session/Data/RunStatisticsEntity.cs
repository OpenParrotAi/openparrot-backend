namespace OpenParrot.Session.Data;

/// <summary>Minimal historical statistics, independent of technical execution content.</summary>
public sealed class RunStatisticsEntity
{
    public required string RunId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
