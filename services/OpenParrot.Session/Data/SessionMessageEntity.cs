namespace OpenParrot.Session.Data;

public sealed class SessionMessageEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string MessageId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public required string Content { get; set; }
    public string? AttachmentsJson { get; set; }
    public string? RunId { get; set; }
    public int Role { get; set; }
    public int Kind { get; set; }
    public int Channel { get; set; }
    public DateTimeOffset Timestamp { get; set; }
}
