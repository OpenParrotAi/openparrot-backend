namespace OpenParrot.Session.Data;

public sealed class AuditEventEntity
{
    public long Id { get; set; }
    public required string EventId { get; set; }
    public required string Service { get; set; }
    public required string Scope { get; set; }
    public required string Action { get; set; }
    public string? AgentId { get; set; }
    public string? UserId { get; set; }
    public required string Status { get; set; }
    public required string Details { get; set; }
    public DateTimeOffset Timestamp { get; set; }
}
