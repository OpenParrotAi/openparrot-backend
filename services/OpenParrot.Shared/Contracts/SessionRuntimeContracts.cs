namespace OpenParrot.Shared.Contracts;

public sealed record SessionRuntimeInfo(
    string AgentId,
    string UserId,
    ChannelKind Channel,
    string? RunId,
    string? Provider,
    string? Model,
    int? InputTokens,
    int? OutputTokens,
    int? TotalTokens,
    DateTimeOffset? ObservedAt,
    int? ContextWindowTokens = null
);

public sealed record SessionClearResult(
    string AgentId,
    string UserId,
    ChannelKind Channel,
    int DeletedMessageCount,
    DateTimeOffset ClearedAt
);