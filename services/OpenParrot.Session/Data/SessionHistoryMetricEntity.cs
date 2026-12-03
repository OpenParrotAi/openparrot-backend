namespace OpenParrot.Session.Data;

public sealed class SessionHistoryMetricEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string AgentId { get; set; }
    public required string UserId { get; set; }
    public int Channel { get; set; }
    public int InputTokens { get; set; }
    public int WarningThreshold { get; set; }
    public bool WarnForChatHistorySize { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public string? RunId { get; set; }
    public string? NotificationId { get; set; }
    public int Provenance { get; set; }
}
