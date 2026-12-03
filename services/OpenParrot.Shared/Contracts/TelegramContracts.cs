namespace OpenParrot.Shared.Contracts;

public sealed record TelegramInboundMessage(
    string AgentId,
    long ChatId,
    long MessageId,
    string? Text,
    string? Username,
    IReadOnlyList<MessageAttachment>? Attachments = null
);

public sealed record TelegramOutboundMessage(
    string AgentId,
    long ChatId,
    string Text,
    string? ParseMode,
    string? ChannelId = null,
    object? ReplyMarkup = null);

public sealed record TelegramChatActionRequest(
    string OperationId,
    string AgentId,
    long ChatId,
    string Action,
    bool Enabled,
    int? MaxDurationSeconds = null
);

public sealed record TelegramDeliveryResponse(
    bool Success,
    string DeliveryId,
    string Channel,
    string? Error
);

public sealed record TelegramChatActionResponse(
    bool Success,
    string OperationId,
    string Channel,
    string? Error
);

/// <summary>
/// Internal request from Route to Connect to enqueue an interactive user_question
/// message on a channel's chat. The optional <see cref="ReplyMarkup"/> is the inline-keyboard
/// JSON that Connect passes straight through to the Telegram <c>sendMessage</c> payload
/// (only used when <see cref="Channel"/> is <c>Telegram</c>). The <see cref="Questions"/>
/// descriptors are stored in the Connect cache so callback_query updates can be
/// resolved without an extra round-trip to Route.
/// </summary>
public sealed record ChannelQuestionDeliveryRequest(
    ChannelKind Channel,
    string AgentId,
    long ChatId,
    string Text,
    string? ParseMode,
    string QuestionId,
    string RunId,
    IReadOnlyList<QuestionDescriptor> Questions,
    object? ReplyMarkup = null,
    string? ChannelId = null,
    string? UserId = null
);

public sealed record QuestionAnswerSubmission(
    int QuestionIndex,
    IReadOnlyList<string>? SelectedLabels,
    string? CustomText
);

/// <summary>
/// Internal request Connect sends to Route to deliver a user's answer to a pending
/// <c>user_question</c>. <see cref="Answers"/> carries the structured v2 answer
/// shape. <see cref="SelectedLabels"/> and <see cref="CustomText"/> are retained
/// for Telegram and older clients.
/// </summary>
public sealed record TelegramQuestionAnswerRequest(
    IReadOnlyList<string>? SelectedLabels,
    string? CustomText,
    IReadOnlyList<QuestionAnswerSubmission>? Answers = null
);
