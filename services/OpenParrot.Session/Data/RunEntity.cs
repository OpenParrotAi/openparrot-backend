namespace OpenParrot.Session.Data;

public sealed class RunEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string RunId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Channel { get; set; }
    public int Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? FailureReason { get; set; }
    public string? CorrelationId { get; set; }
    public string? JobId { get; set; }
}