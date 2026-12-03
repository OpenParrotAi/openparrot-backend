namespace OpenParrot.Session.Data;

public sealed class ChatSessionEntity
{
    public string? ProjectId { get; set; }
    public long? SortPosition { get; set; }
    public long Id { get; set; }
    public required string ChatSessionId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Channel { get; set; }
    public required string Title { get; set; }
    public bool IsDefault { get; set; }
    public bool TitleIsManual { get; set; }
    public bool TitleGenerated { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; }
}
