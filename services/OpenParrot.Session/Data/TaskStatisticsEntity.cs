namespace OpenParrot.Session.Data;

/// <summary>Minimal historical statistics, independent of technical execution content.</summary>
public sealed class TaskStatisticsEntity
{
    public required string TaskId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}
