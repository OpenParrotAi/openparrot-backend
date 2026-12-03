namespace OpenParrot.Session.Data;

public sealed class TaskEntity
{
    public long Id { get; set; }
    public required string TaskId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public required string Title { get; set; }
    public required string Description { get; set; }
    public int Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? RunId { get; set; }
    public string? ResultSummary { get; set; }
    public string? FailureReason { get; set; }
    public string? ConfiguredArtifactsJson { get; set; }
}