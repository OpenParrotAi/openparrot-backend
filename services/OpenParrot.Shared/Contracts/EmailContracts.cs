namespace OpenParrot.Shared.Contracts;

// -------- Account (shared mailbox) --------

public sealed record EmailAccountSettingsRecord(
    string AccountId,
    string DisplayName,
    bool Enabled,
    string ImapHost,
    int ImapPort,
    bool ImapUseSsl,
    string ImapUsername,
    bool HasImapPassword,
    string SmtpHost,
    int SmtpPort,
    string SmtpSecurity,
    string SmtpUsername,
    bool HasSmtpPassword,
    string FromAddress,
    DateTimeOffset UpdatedAt,
    string? OwnerUserId = null
);

public sealed record EmailAccountSettingsUpsert(
    string DisplayName,
    bool Enabled,
    string ImapHost,
    int ImapPort,
    bool ImapUseSsl,
    string ImapUsername,
    string? ImapPassword = null,
    bool ClearImapPassword = false,
    string SmtpHost = "",
    int SmtpPort = 587,
    string SmtpSecurity = "StartTls",
    string SmtpUsername = "",
    string? SmtpPassword = null,
    bool ClearSmtpPassword = false,
    string FromAddress = "",
    string? OwnerUserId = null,
    bool OwnerUserIdSpecified = false
);

public sealed record EmailAccountTestResult(
    bool ImapOk,
    string? ImapError,
    bool SmtpOk,
    string? SmtpError
);

// -------- Polling state (per account) --------

public sealed record EmailAccountPollingRecord(
    string AccountId,
    string Folder,
    int PollingIntervalSeconds,
    uint? LastSeenImapUid,
    bool Enabled,
    DateTimeOffset UpdatedAt
);

public sealed record EmailAccountPollingUpsert(
    string Folder = "INBOX",
    int PollingIntervalSeconds = 300,
    bool Enabled = true
);

// -------- Routing rules (N:M via account-owned rules) --------

public sealed record EmailRoutingRuleRecord(
    string RuleId,
    string AccountId,
    int Priority,
    string? MatchFolder,
    string? MatchFromContains,
    string? MatchToContains,
    string? MatchSubjectContains,
    string TargetAgentId,
    bool Enabled,
    DateTimeOffset UpdatedAt
);

public sealed record EmailRoutingRuleUpsert(
    string TargetAgentId,
    int Priority = 100,
    string? MatchFolder = null,
    string? MatchFromContains = null,
    string? MatchToContains = null,
    string? MatchSubjectContains = null,
    bool Enabled = true
);

public sealed record EmailRoutingRuleReorder(
    IReadOnlyList<string> OrderedRuleIds
);

public sealed record AgentEmailAccountSummary(
    string AccountId,
    string DisplayName,
    string FromAddress,
    string Folder,
    bool AccountEnabled,
    bool HasEnabledRule
);

// -------- Internal runtime (Settings -> Connect/Route) --------

public sealed record EmailAccountRuntimeRecord(
    string AccountId,
    bool Enabled,
    string DisplayName,
    string ImapHost,
    int ImapPort,
    bool ImapUseSsl,
    string ImapUsername,
    string ImapPassword,
    string SmtpHost,
    int SmtpPort,
    string SmtpSecurity,
    string SmtpUsername,
    string SmtpPassword,
    string FromAddress,
    string Folder,
    int PollingIntervalSeconds,
    uint? LastSeenImapUid,
    IReadOnlyList<EmailRoutingRuleRecord> EnabledRules,
    DateTimeOffset UpdatedAt
);

public sealed record ScheduledEmailDeliveryTargetRecord(
    string AccountId,
    string ToAddress,
    DateTimeOffset UpdatedAt
);

// -------- Runtime messages (Connect <-> Route) --------

public sealed record EmailInboundMessage(
    string AgentId,
    string AccountId,
    uint ImapUid,
    string MessageId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string BodyText,
    string? BodyHtml,
    DateTimeOffset Date,
    IReadOnlyList<MessageAttachment>? Attachments = null
);

public sealed record EmailOutboundMessage(
    string AgentId,
    string AccountId,
    IReadOnlyList<string> To,
    IReadOnlyList<string>? Cc,
    string Subject,
    string BodyText,
    string? BodyHtml = null,
    IReadOnlyList<string>? AttachmentPaths = null,
    string? InReplyToMessageId = null,
    bool BypassAgentRoutingValidation = false
);

public sealed record EmailDeliveryResponse(
    bool Success,
    string DeliveryId,
    string Channel,
    string? Error
);

public sealed record EmailMarkRequest(
    string AgentId,
    string AccountId,
    uint ImapUid,
    string Folder,
    bool Read
);

public sealed record EmailFetchRequest(
    string AgentId,
    string AccountId,
    string? Folder = null,
    bool UnseenOnly = false,
    int Limit = 20,
    uint? SinceUid = null
);

public sealed record EmailFetchResult(
    IReadOnlyList<EmailInboundMessage> Messages
);
