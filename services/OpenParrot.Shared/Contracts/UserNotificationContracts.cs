namespace OpenParrot.Shared.Contracts;

public sealed record UserNotificationRecord(
    string NotificationId,
    string UserId,
    string Source,
    string Severity,
    string Title,
    string Message,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt = null,
    string? AgentId = null,
    string? TaskId = null,
    string? JobId = null,
    string? RunId = null,
    string? PlanId = null,
    string? TemplateId = null,
    string? MetadataJson = null
);

public sealed record UserNotificationCreate(
    string UserId,
    string Source,
    string Severity,
    string Title,
    string Message,
    string? NotificationId = null,
    DateTimeOffset? CreatedAt = null,
    string? AgentId = null,
    string? TaskId = null,
    string? JobId = null,
    string? RunId = null,
    string? PlanId = null,
    string? TemplateId = null,
    string? MetadataJson = null
);

public sealed record UserNotificationListResponse(
    [property: System.Text.Json.Serialization.JsonPropertyName("items")] IReadOnlyList<UserNotificationRecord> Items,
    int UnreadCount,
    string? NextCursor = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<UserNotificationRecord> Notifications => Items;
}

public sealed record UserNotificationMarkAllReadRequest(string UserId);
