namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Purpose-scoped, secret-free channel operations. Provider credentials never
/// leave Settings and Egress; callers identify the configured account/channel.
/// </summary>
public sealed record EgressChannelAttachment(
    string FileName,
    string MediaType,
    string Base64Data,
    long SizeBytes);

public sealed record EgressEmailSendRequest(
    EmailOutboundMessage Message,
    IReadOnlyList<EgressChannelAttachment>? Attachments = null);

public sealed record EgressEmailSendResult(bool Success, string? ErrorCode = null, string? SafeMessage = null);

public sealed record EgressEmailPollRequest(string AccountId, int MaximumMessages = 100);

public sealed record EgressEmailPollItem(
    string TargetAgentId,
    EmailInboundMessage Message,
    string SenderAddress);

public sealed record EgressEmailPollResult(
    string AccountId,
    int PollingIntervalSeconds,
    IReadOnlyList<EgressEmailPollItem> Messages,
    uint? LastSeenUid,
    bool Enabled);

public sealed record EgressEmailFetchRequest(EmailFetchRequest Request);

public sealed record EgressEmailMarkRequest(EmailMarkRequest Request);

public sealed record EgressEmailOperationResult(bool Success, string? ErrorCode = null, string? SafeMessage = null);

public sealed record EgressEmailTestRequest(EmailAccountSettingsUpsert Settings);

public sealed record EgressTelegramSendRequest(
    string AgentId,
    long ChatId,
    string Text,
    string? ChannelId = null,
    string? ParseMode = null,
    string? ReplyMarkupJson = null);

public sealed record EgressTelegramSendResult(
    bool Success,
    int ChunkCount,
    int RemovedParseModeChunkCount,
    long? MessageId = null,
    string? ErrorCode = null,
    string? SafeMessage = null);

public sealed record EgressTelegramActionRequest(
    string AgentId,
    long ChatId,
    string Action);

public sealed record EgressTelegramPollRequest(string AgentId, long Offset, int TimeoutSeconds = 25);

public sealed record EgressTelegramPollResult(
    string AgentId,
    string? ChannelId,
    string UpdatesJson,
    IReadOnlyList<TelegramChannelAllowedUserRecord> AllowedUsers,
    string ParseMode,
    bool PollingEnabled,
    bool PollingConflict = false);

public sealed record EgressTelegramCallbackRequest(
    string AgentId,
    string CallbackQueryId,
    string? Text = null,
    bool ShowAlert = false);

public sealed record EgressTelegramEditRequest(
    string AgentId,
    long ChatId,
    long MessageId,
    string? Text = null,
    string? ReplyMarkupJson = null);

public sealed record EgressTelegramFileRequest(string AgentId, string FileId);

public sealed record EgressTelegramFileResult(
    bool Success,
    string? FileName,
    string? MediaType,
    string? Base64Data,
    long SizeBytes,
    string? ErrorCode = null);

public sealed record EgressTelegramOperationResult(bool Success, string? ErrorCode = null, string? SafeMessage = null);
