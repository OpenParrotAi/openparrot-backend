namespace OpenParrot.Shared.Contracts;

public sealed record AuditEvent(
    string EventId,
    string Service,
    string Scope,
    string Action,
    string? AgentId,
    string? UserId,
    string Status,
    string Details,
    DateTimeOffset Timestamp,
    string? RunId = null
);
