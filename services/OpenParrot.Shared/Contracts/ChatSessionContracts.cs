namespace OpenParrot.Shared.Contracts;

public sealed record ChatSessionRecord(string ChatSessionId, string AgentId, string Title,
    DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt, bool IsWorking = false, bool HasPendingQuestion = false, string? ProjectId = null);
public sealed record ChatSessionUsage(
    long InputTokens,
    long OutputTokens,
    decimal EstimatedCost,
    int UsageRecordCount,
    int KnownCostRecordCount,
    int ReestimatedCostRecordCount,
    int UnavailableCostRecordCount,
    int MissingInputTokenRecordCount,
    int MissingOutputTokenRecordCount,
    DateTimeOffset? FirstActivityAt,
    DateTimeOffset? LastActivityAt,
    int UsageRetentionDays)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record ChatSessionRename(string Title);
public sealed record ChatSessionResolve(string UserId, ChannelKind Channel, string? ChatSessionId = null, bool Create = false);

public sealed record ChatSessionActivityRequest(string UserId, IReadOnlyList<string> ChatSessionIds);
public sealed record ChatActivityStatus(string State, string? RunId = null, string? ToolName = null, DateTimeOffset? RunCreatedAt = null);

public sealed record ChatNavigationGroup(string GroupKey, string? ProjectId, int TotalCount, int MatchingCount,
    bool? Collapsed, bool ManualOrder, long Revision);
public sealed record ChatNavigationGroupUpdate(long Revision, bool? Collapsed = null, bool ResetOrder = false);
public sealed record ChatNavigationMove(long Revision, string ChatSessionId, string Placement,
    string? TargetChatSessionId = null);

public static class ChatSessionQuery
{
    public static string For(string? id) => string.IsNullOrWhiteSpace(id) ? "" : $"&chatSessionId={Uri.EscapeDataString(id)}";
}
