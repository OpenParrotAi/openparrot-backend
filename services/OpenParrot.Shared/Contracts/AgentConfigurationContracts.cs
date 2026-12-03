using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Contracts;

public sealed record LegacyAgentTelegramConfiguration(
    bool Enabled,
    string? BotToken,
    string? BotTokenSecretRef = null,
    IReadOnlyList<long>? AllowedChatIds = null,
    bool PollingEnabled = false,
    string? ParseMode = null
);

public sealed record LegacyWorkspaceAgentConfiguration(
    string AgentId,
    string DisplayName,
    string Description,
    LlmProviderKind Provider,
    string Model,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? ToolAllowlist = null,
    int? MaxToolIterations = null,
    IReadOnlyList<string>? AllowedToolRiskLevels = null,
    LegacyAgentTelegramConfiguration? Telegram = null
)
{
    public DateTimeOffset? AvatarUpdatedAt { get; init; }
    public IReadOnlyList<string>? SkillAllowlist { get; init; }
    public IReadOnlyList<string>? DelegationAllowlist { get; init; }
}

public enum AgentKind
{
    UserAgent,
    BackofficeAgent
}

public sealed record AgentConfiguration(
    string AgentId,
    string DisplayName,
    string Description,
    LlmProviderKind Provider,
    string Model,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? ToolAllowlist = null,
    int? MaxToolIterations = null,
    IReadOnlyList<string>? AllowedToolRiskLevels = null
)
{
    public LlmProviderKind? SecondaryProvider { get; init; }
    public string? SecondaryModel { get; init; }
    public DateTimeOffset? AvatarUpdatedAt { get; init; }
    public IReadOnlyList<string>? SkillAllowlist { get; init; }
    public IReadOnlyList<string>? DelegationAllowlist { get; init; }
    public AgentKind Kind { get; init; } = AgentKind.UserAgent;
    /// <summary>Nullable = system/shared agent visible to all users.</summary>
    public string? OwnerUserId { get; init; }
}

public sealed record AgentConfigurationUpsert(
    string DisplayName,
    string Description,
    LlmProviderKind Provider,
    string Model,
    IReadOnlyList<string>? ToolAllowlist = null,
    int? MaxToolIterations = null,
    IReadOnlyList<string>? AllowedToolRiskLevels = null
)
{
    public LlmProviderKind? SecondaryProvider { get; init; }
    public string? SecondaryModel { get; init; }
    public IReadOnlyList<string>? SkillAllowlist { get; init; }
    public IReadOnlyList<string>? DelegationAllowlist { get; init; }
    public AgentKind Kind { get; init; } = AgentKind.UserAgent;
    public string? PreviousAgentId { get; init; }
    /// <summary>Nullable = system/shared. Only admins can change ownership; ignored for non-admin callers.</summary>
    public string? OwnerUserId { get; init; }
    /// <summary>When true and OwnerUserId is provided, the request is explicit — otherwise existing value is preserved.</summary>
    public bool OwnerUserIdSpecified { get; init; }
}

public sealed record AgentConfigurationSummary(
    string AgentId,
    string DisplayName,
    string Description,
    LlmProviderKind Provider,
    string Model,
    DateTimeOffset UpdatedAt
)
{
    public DateTimeOffset? AvatarUpdatedAt { get; init; }
    public IReadOnlyList<string>? DelegationAllowlist { get; init; }
    public AgentKind Kind { get; init; } = AgentKind.UserAgent;
    public string? OwnerUserId { get; init; }
}

public sealed record DelegationTargetSummary(
    string AgentId,
    string DisplayName,
    string Description
);

/// <summary>
/// A delegation target offered to workflow editors: an agent the owning agent is
/// allowed to delegate to, including its kind so clients can render it correctly.
/// </summary>
public sealed record DelegationTargetOption(
    string AgentId,
    string DisplayName,
    string Description,
    AgentKind Kind
)
{
    public DateTimeOffset? AvatarUpdatedAt { get; init; }
}

public sealed record UserAgentAssignmentsRecord(
    string UserId,
    IReadOnlyList<string> AgentIds,
    DateTimeOffset UpdatedAt
);

public sealed record UserAgentAssignmentsUpsert(IReadOnlyList<string> AgentIds);

public sealed record AgentMarkdownDocument(
    string AgentId,
    string Markdown,
    DateTimeOffset UpdatedAt
);

public sealed record AgentMarkdownUpsert(string Markdown);

public sealed record AgentMemoryDocument(
    string AgentId,
    string Memory,
    DateTimeOffset UpdatedAt,
    string? UserId = null
);

public sealed record AgentMemoryUpsert(
    string Content,
    string? Mode = null
);

public sealed record UserAgentMemorySummary(
    string UserId,
    string AgentId,
    DateTimeOffset UpdatedAt
);

public sealed record UserVaultProfile(
    string UserId,
    string WorkspaceId,
    string DisplayName,
    bool IsRuntimePersonalVault,
    bool Enabled,
    string AccessMode,
    string InstructionsMarkdown,
    string? DefaultInboxFolder,
    string? TemplatesFolder,
    IReadOnlyList<string>? AllowedWriteFolders,
    IReadOnlyList<string>? DeniedFolders,
    string LinkStyle,
    string ConflictPolicy,
    DateTimeOffset UpdatedAt,
    string? AgentAccessMode = null
);

public sealed record UserWorkspaceProfile(
    string UserId,
    string WorkspaceId,
    string DisplayName,
    bool IsRuntimePersonalVault,
    bool Enabled,
    string AccessMode,
    string InstructionsMarkdown,
    string? DefaultInboxFolder,
    string? TemplatesFolder,
    IReadOnlyList<string>? AllowedWriteFolders,
    IReadOnlyList<string>? DeniedFolders,
    string LinkStyle,
    string ConflictPolicy,
    DateTimeOffset UpdatedAt,
    string? AgentAccessMode = null
);

public sealed record UserVaultProfileUpsert(
    bool Enabled,
    string AccessMode,
    string? InstructionsMarkdown = null,
    string? DefaultInboxFolder = null,
    string? TemplatesFolder = null,
    IReadOnlyList<string>? AllowedWriteFolders = null,
    IReadOnlyList<string>? DeniedFolders = null,
    string? LinkStyle = null,
    string? ConflictPolicy = null
);

public sealed record UserWorkspaceCreateRequest(
    string Name,
    bool Enabled = true,
    bool IsRuntimePersonalVault = false,
    string AccessMode = "readWrite",
    string? InstructionsMarkdown = null,
    string? DefaultInboxFolder = null,
    string? TemplatesFolder = null,
    IReadOnlyList<string>? AllowedWriteFolders = null,
    IReadOnlyList<string>? DeniedFolders = null,
    string? LinkStyle = null,
    string? ConflictPolicy = null
);

public sealed record UserWorkspaceUpdateRequest(
    bool Enabled,
    bool IsRuntimePersonalVault,
    string AccessMode,
    string? InstructionsMarkdown = null,
    string? DefaultInboxFolder = null,
    string? TemplatesFolder = null,
    IReadOnlyList<string>? AllowedWriteFolders = null,
    IReadOnlyList<string>? DeniedFolders = null,
    string? LinkStyle = null,
    string? ConflictPolicy = null
);

public sealed record UserWorkspaceRenameRequest(
    string? Name = null,
    bool? Enabled = null
);

public sealed record UserVaultProbeRequest(string WorkspaceId);

public sealed record UserVaultProbeResult(
    bool Reachable,
    bool Exists,
    bool IsDirectory,
    string? Error = null
);

public sealed record AgentJobDocumentEntry(
    string JobId,
    string Name,
    string Description,
    string Schedule,
    string Message,
    bool Enabled = true,
    string? TimeZone = null,
    string? CreatorUserId = null,
    JobExecutionMode ExecutionMode = JobExecutionMode.Message,
    string? DelegationTemplateId = null
);

public sealed record AgentJobsStructuredDocument(
    string AgentId,
    IReadOnlyList<AgentJobDocumentEntry> Jobs,
    DateTimeOffset UpdatedAt
);

public sealed record AgentJobsStructuredUpsert(IReadOnlyList<AgentJobDocumentEntry> Jobs);

// Preferences cannot carry administrative permissions, even through older clients.
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record PersonalVaultPreferences(
    string? InstructionsMarkdown = null,
    string? DefaultInboxFolder = null,
    string? TemplatesFolder = null,
    string? LinkStyle = null);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record PersonalVaultPolicy(
    string AgentAccessMode,
    IReadOnlyList<string>? AllowedWriteFolders = null,
    IReadOnlyList<string>? DeniedFolders = null);

public static class PersonalVaultAccess
{
    public static string EffectiveAgentMode(UserVaultProfile profile)
    {
        if (!profile.Enabled) return "none";
        var mode = profile.AgentAccessMode ?? profile.AccessMode;
        if (mode is not ("readOnly" or "readWrite")) return "none";
        return mode == "readWrite" && profile.AccessMode == "readWrite" ? "readWrite" : "readOnly";
    }
}
