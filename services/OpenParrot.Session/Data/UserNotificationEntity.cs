namespace OpenParrot.Session.Data;

public sealed class UserNotificationEntity
{
    public long Id { get; set; }
    public string NotificationId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
    public string? AgentId { get; set; }
    public string? TaskId { get; set; }
    public string? JobId { get; set; }
    public string? RunId { get; set; }
    public string? PlanId { get; set; }
    public string? TemplateId { get; set; }
    public string? MetadataJson { get; set; }
}
