using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Contracts;

public enum AgentDocumentType
{
    Markdown,
    Memory,
    Jobs
}

public sealed record AgentDocumentRecord(
    string AgentId,
    AgentDocumentType DocumentType,
    string ContentFormat,
    string ContentText,
    DateTimeOffset UpdatedAt,
    int Version,
    string ETag
);

public sealed record AgentDocumentUpsert(
    string ContentText,
    string? ContentFormat = null
);

public enum JobExecutionMode
{
    Message,
    DelegationTemplate
}

public sealed class JobExecutionModeJsonConverter : JsonConverter<JobExecutionMode>
{
    public override JobExecutionMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var numericValue))
        {
            return Enum.IsDefined(typeof(JobExecutionMode), numericValue)
                ? (JobExecutionMode)numericValue
                : throw new JsonException($"Unsupported job execution mode value '{numericValue}'.");
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Job execution mode must be a string.");
        }

        var value = reader.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return JobExecutionMode.Message;
        }

        return value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant() switch
        {
            "message" or "direct" or "default" => JobExecutionMode.Message,
            "delegationtemplate" or "delegation" or "workflow" or "plantemplate" => JobExecutionMode.DelegationTemplate,
            _ when Enum.TryParse<JobExecutionMode>(value, ignoreCase: true, out var parsed) => parsed,
            _ => throw new JsonException($"Unsupported job execution mode '{value}'. Use 'Message' or 'DelegationTemplate'.")
        };
    }

    public override void Write(Utf8JsonWriter writer, JobExecutionMode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(Enum.IsDefined(value) ? value.ToString() : JobExecutionMode.Message.ToString());
    }
}

public sealed record SettingsJobRecord(
    string AgentId,
    string JobId,
    string Name,
    string Description,
    string Schedule,
    string Message,
    bool Enabled,
    string? TimeZone,
    DateTimeOffset UpdatedAt,
    string? CreatorUserId = null,
    JobExecutionMode ExecutionMode = JobExecutionMode.Message,
    string? DelegationTemplateId = null
);

public sealed record SettingsJobCreate(
    string AgentId,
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

public sealed record SettingsJobUpsert(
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

public enum SkillAvailability
{
    User,
    Global
}

public enum SkillEditability
{
    User,
    Global
}

public enum SkillAgentAllowance
{
    AlwaysAllowed,
    AllowanceRequired
}

public enum SkillType
{
    AgentSkill,
    UserSkill
}

public sealed record SkillRecord(
    string Name,
    string Description,
    string Markdown,
    DateTimeOffset UpdatedAt,
    string? OwnerAgentId = null,
    string? OwnerUserId = null,
    string? ShortName = null,
    IReadOnlyList<string>? Synonyms = null,
    SkillAvailability Availability = SkillAvailability.User,
    SkillEditability Editability = SkillEditability.User,
    SkillAgentAllowance AgentAllowance = SkillAgentAllowance.AlwaysAllowed,
    SkillType SkillType = SkillType.AgentSkill
)
{
    public bool IsCustom => !string.IsNullOrWhiteSpace(OwnerAgentId);
    public bool IsUserOwned => !string.IsNullOrWhiteSpace(OwnerUserId);
}

public sealed record SkillCreate(
    string Name,
    string Description,
    string Markdown,
    string? OwnerAgentId = null,
    string? OwnerUserId = null,
    string? ShortName = null,
    IReadOnlyList<string>? Synonyms = null,
    SkillAvailability Availability = SkillAvailability.User,
    SkillEditability Editability = SkillEditability.User,
    SkillAgentAllowance AgentAllowance = SkillAgentAllowance.AlwaysAllowed,
    SkillType SkillType = SkillType.AgentSkill
);

public sealed record SkillUpsert(
    string Description,
    string Markdown,
    string? OwnerAgentId = null,
    string? OwnerUserId = null,
    string? ShortName = null,
    IReadOnlyList<string>? Synonyms = null,
    SkillAvailability? Availability = null,
    SkillEditability? Editability = null,
    SkillAgentAllowance? AgentAllowance = null,
    SkillType? SkillType = null
);

public sealed record ToolRecord(
    string Name,
    ToolDefinition Definition,
    string DefinitionJson,
    DateTimeOffset UpdatedAt,
    string Source = "settings",
    bool IsEditable = true,
    string? Kind = null,
    string? PackageRevision = null,
    string? SignerName = null,
    string? SignerFingerprint = null,
    bool? Enabled = null,
    DateTimeOffset? InstalledAt = null
);

public sealed record ToolCreate(ToolDefinition Definition);

public sealed record ToolUpsert(ToolDefinition Definition);

public sealed record ToolDependencyAgent(string AgentId, string Pattern);
public sealed record ToolDependencies(IReadOnlyList<ToolDependencyAgent> AgentAllowlist, bool WebSearch);

public sealed record ExternalToolRuntimeConfigRecord(
    string ToolName,
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<string> SecretKeys,
    IReadOnlyDictionary<string, string> SecretPreviews,
    DateTimeOffset? UpdatedAt
);

public sealed record ExternalToolRuntimeConfigUpsert(
    IReadOnlyDictionary<string, string>? Values = null,
    IReadOnlyDictionary<string, string>? SecretValues = null,
    IReadOnlyList<string>? ClearSecretKeys = null
);

public sealed record McpServerRecord(
    string ServerId,
    string DisplayName,
    string Description,
    bool Enabled,
    string Transport,
    string? Command,
    IReadOnlyList<string> Arguments,
    string? Url,
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<string> SecretKeys,
    IReadOnlyDictionary<string, string> SecretPreviews,
    DateTimeOffset UpdatedAt
);

public sealed record McpServerUpsert(
    string DisplayName,
    string Description,
    bool Enabled,
    string Transport,
    string? Command = null,
    IReadOnlyList<string>? Arguments = null,
    string? Url = null,
    IReadOnlyDictionary<string, string>? Values = null,
    IReadOnlyDictionary<string, string>? SecretValues = null,
    IReadOnlyList<string>? ClearSecretKeys = null
);

public enum SettingsChannelKind
{
    Telegram,
    Email
}

public sealed record ProviderModelPricingRecord(
    string Model,
    decimal? InputPricePerMillionTokens,
    decimal? OutputPricePerMillionTokens
)
{
    public string PriceSource { get; init; } = "manual";
    public string CurrencyCode { get; init; } = "USD";
}

public enum ProviderCredentialState
{
    Missing,
    Present,
    ReentryRequired
}

public sealed record ProviderSettingsRecord(
    LlmProviderKind Provider,
    bool HasApiKey,
    string? ApiKeyPreview,
    IReadOnlyList<string> AvailableModels,
    IReadOnlyList<string> EnabledModels,
    IReadOnlyList<ProviderModelPricingRecord> ModelPricing,
    string? BaseUrl,
    decimal? MonthlyMoneyCap,
    long? MonthlyTokenCap,
    DateTimeOffset? UpdatedAt
)
{
    public string CurrencyCode { get; init; } = "USD";
    public IReadOnlyList<ProviderModelPricingRecord> ImportedModelPricing { get; init; } = [];
    public bool CurrencyLocked { get; init; }
    public ProviderCredentialState ApiKeyState { get; init; } =
        HasApiKey ? ProviderCredentialState.Present : ProviderCredentialState.Missing;
}

public sealed record ProviderRuntimeSettingsRecord(
    LlmProviderKind Provider,
    bool HasApiKey,
    IReadOnlyList<string> EnabledModels,
    IReadOnlyList<ProviderModelPricingRecord> ModelPricing,
    DateTimeOffset? UpdatedAt
)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record ProviderRuntimeConnectionRecord(
    LlmProviderKind Provider,
    string BaseUrl,
    string CredentialOrigin,
    string? ApiKey,
    ProviderCredentialState ApiKeyState,
    DateTimeOffset? UpdatedAt
);

public sealed record ProviderSettingsUpsert(
    string? ApiKey = null,
    bool ClearApiKey = false,
    IReadOnlyList<string>? EnabledModels = null,
    IReadOnlyList<ProviderModelPricingRecord>? ModelPricing = null,
    string? BaseUrl = null,
    decimal? MonthlyMoneyCap = null,
    long? MonthlyTokenCap = null
)
{
    public string CurrencyCode { get; init; } = "USD";
}

public enum WebSearchProviderKind
{
    Disabled,
    Google,
    Tavily,
    ExternalTool
}

public sealed record WebSearchSettingsRecord(
    WebSearchProviderKind Provider,
    bool HasTavilyApiKey,
    string? TavilyApiKeyPreview,
    string? ExternalToolName,
    string SearchDepth,
    int MaxResults,
    bool IncludeAnswer,
    DateTimeOffset? UpdatedAt
);

public sealed record WebSearchSettingsUpsert(
    WebSearchProviderKind Provider,
    string? TavilyApiKey = null,
    bool ClearTavilyApiKey = false,
    string? ExternalToolName = null,
    string? SearchDepth = null,
    int? MaxResults = null,
    bool? IncludeAnswer = null
);

public sealed record WebSearchRuntimeSettingsRecord(
    WebSearchProviderKind Provider,
    bool HasTavilyApiKey,
    string? ExternalToolName,
    string SearchDepth,
    int MaxResults,
    bool IncludeAnswer,
    DateTimeOffset? UpdatedAt
);

public sealed record WebSearchRuntimeConnectionRecord(
    WebSearchProviderKind Provider,
    string? TavilyApiKey,
    string? ExternalToolName,
    string SearchDepth,
    int MaxResults,
    bool IncludeAnswer,
    DateTimeOffset? UpdatedAt
);

public sealed record TelegramChannelSettingsRecord(
    string ChannelId,
    string DisplayName,
    bool Enabled,
    bool HasBotToken,
    string? BotTokenPreview,
    bool PollingEnabled,
    string? ParseMode,
    DateTimeOffset UpdatedAt,
    string? AssignedAgentId = null,
    string? AssignedAgentDisplayName = null,
    IReadOnlyList<TelegramChannelAllowedUserRecord>? AllowedUsers = null
);

public sealed record TelegramChannelAllowedUserRecord(
    string UserId,
    long ChatId,
    DateTimeOffset UpdatedAt,
    string? DisplayName = null,
    string? Email = null
);

public sealed record TelegramChannelAllowedUserUpsert(
    string UserId,
    long ChatId
);

public sealed record TelegramChannelSettingsUpsert(
    string DisplayName,
    bool Enabled,
    string? BotToken = null,
    bool ClearBotToken = false,
    bool PollingEnabled = false,
    string? ParseMode = null,
    string? AssignedAgentId = null,
    bool AssignedAgentIdSpecified = false,
    IReadOnlyList<TelegramChannelAllowedUserUpsert>? AllowedUsers = null
);

public sealed record AgentChannelBindingRecord(
    string AgentId,
    SettingsChannelKind ChannelKind,
    string ChannelId,
    bool Enabled,
    DateTimeOffset UpdatedAt
);

public sealed record AgentChannelBindingUpsert(
    string ChannelId,
    bool Enabled = true
);

public sealed record WorkspaceAgentSettingsRecord(
    string GlobalInstructions,
    DateTimeOffset UpdatedAt
);

public sealed record WorkspaceAgentSettingsUpsert(string GlobalInstructions);

public sealed record ChatHistorySettingsRecord(
    bool WarningEnabled,
    int WarningInputTokenThreshold,
    DateTimeOffset UpdatedAt
);

public sealed record ChatHistorySettingsUpsert(
    bool WarningEnabled,
    int WarningInputTokenThreshold
);

public sealed record TelegramAgentRuntimeBindingRecord(
    string AgentId,
    string ChannelId,
    bool Enabled,
    string BotToken,
    bool PollingEnabled,
    string ParseMode,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<TelegramChannelAllowedUserRecord> AllowedUsers
);

public sealed record TelegramChannelRuntimeRecord(
    string ChannelId,
    bool Enabled,
    string BotToken,
    string ParseMode,
    DateTimeOffset UpdatedAt,
    string? AgentId = null,
    IReadOnlyList<TelegramChannelAllowedUserRecord>? AllowedUsers = null
);

public sealed record ScheduledTelegramDeliveryTargetRecord(
    string ChannelId,
    long ChatId,
    string ParseMode,
    DateTimeOffset UpdatedAt
);

public sealed record AgentRuntimeSettingsDocument(
    AgentConfiguration Agent,
    WorkspaceAgentSettingsRecord Workspace,
    AgentDocumentRecord? MarkdownDocument,
    IReadOnlyList<SettingsJobRecord> Jobs,
    IReadOnlyList<SkillRecord> Skills,
    IReadOnlyList<ToolRecord> Tools
)
{
    public IReadOnlyList<DelegationTargetSummary> DelegationTargets { get; init; } = [];
}

public sealed record SettingsReadRequest(
    string ResourceType,
    string? AgentId = null,
    string? ShortName = null,
    string? Name = null
);

public sealed record SettingsWriteRequest(
    string ResourceType,
    string? AgentId = null,
    string? Operation = null,
    string? Mode = null,
    string? Content = null,
    string? Memory = null,
    string? ShortName = null,
    string? Name = null,
    string? Description = null,
    string? Markdown = null,
    SkillAvailability? Availability = null,
    SkillEditability? Editability = null,
    SkillAgentAllowance? AgentAllowance = null,
    SkillType? SkillType = null,
    string? JobId = null,
    IReadOnlyList<AgentJobDocumentEntry>? Jobs = null,
    AgentJobDocumentEntry? Job = null,
    AgentConfigurationUpsert? Agent = null,
    ToolDefinition? Definition = null
);

/// <summary>Non-secret stored model prices for read-only statistics estimates.</summary>
public sealed record ProviderPricingSnapshot(
    string Provider,
    IReadOnlyList<ProviderModelPricingRecord> ModelPricing,
    DateTimeOffset? UpdatedAt)
{
    public string CurrencyCode { get; init; } = "USD";
}
