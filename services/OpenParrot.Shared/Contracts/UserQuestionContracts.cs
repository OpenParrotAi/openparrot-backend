namespace OpenParrot.Shared.Contracts;

public sealed record AgentQuestionPayload(
    string RunId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    string QuestionId,
    string ToolCallId,
    IReadOnlyList<QuestionDescriptor> Questions,
    string? OwnerAgentId = null,
    string? AskingAgentDisplayName = null);

public sealed record AgentQuestionNotificationPayload(
    string RunId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    string QuestionId,
    IReadOnlyList<string> Headers,
    string Preview,
    DateTimeOffset CreatedAt,
    string? OwnerAgentId = null,
    string? AskingAgentDisplayName = null);

public sealed record QuestionDescriptor(
    string Header,
    string Question,
    string Type,
    IReadOnlyList<QuestionOption>? Options,
    bool AllowCustom);

public sealed record QuestionOption(
    string Label,
    string? Description);

/// <summary>
/// Result returned to the model by the <c>user_question</c> tool.
/// </summary>
public sealed record UserQuestionAnswer(
    string Header,
    IReadOnlyList<string> SelectedLabels,
    string? CustomText);

public sealed record UserQuestionResult(
    string Status,
    IReadOnlyList<UserQuestionAnswer> Answers);
