namespace OpenParrot.Session.Data;

public sealed class SessionContextCheckpointEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Channel { get; set; }
    public required string Summary { get; set; }
    public long CompactedThroughSequence { get; set; }
    public required string SourceOperationId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
