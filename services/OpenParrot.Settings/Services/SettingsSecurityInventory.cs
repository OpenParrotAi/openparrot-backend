using System.Reflection;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services;

public enum SettingsFieldProtectionClass
{
    NonSecret,
    SensitivePlaintext,
    SecretProtected
}

public sealed record SettingsFieldProtectionRecord(
    string EntityName,
    string PropertyName,
    SettingsFieldProtectionClass ProtectionClass,
    string Notes);

public static class SettingsSecurityInventory
{
    public static IReadOnlyList<Type> PersistedEntityTypes { get; } =
    [
        typeof(WorkspaceSettingsEntity),
        typeof(AgentEntity),
        typeof(AgentDocumentEntity),
        typeof(ProviderSettingsEntity),
        typeof(UserLocalizationEntity),
        typeof(BillingCurrencyEntity),
        typeof(WebSearchSettingsEntity),
        typeof(TelegramChannelSettingsEntity),
        typeof(TelegramChannelAllowedUserEntity),
        typeof(AgentChannelBindingEntity),
        typeof(JobEntity),
        typeof(UserAgentAssignmentEntity),
        typeof(UserAgentMemoryDocumentEntity),
        typeof(UserVaultProfileEntity),
        typeof(SkillEntity),
        typeof(ToolEntity),
        typeof(ExternalToolRuntimeConfigEntity),
        typeof(McpServerEntity),
        typeof(EmailAccountSettingsEntity),
        typeof(AgentEmailBindingExtrasEntity),
        typeof(EmailAccountPollingStateEntity),
        typeof(EmailRoutingRuleEntity)
    ];

    public static IReadOnlyList<Type> PublicResponseContracts { get; } =
    [
        typeof(ProviderSettingsRecord),
        typeof(LocalizationPreferences),
        typeof(BillingCurrency),
        typeof(ProviderRuntimeSettingsRecord),
        typeof(ProviderPricingSnapshot),
        typeof(ChatHistorySettingsRecord),
        typeof(WebSearchSettingsRecord),
        typeof(WebSearchRuntimeSettingsRecord),
        typeof(ExternalToolRuntimeConfigRecord),
        typeof(TelegramChannelSettingsRecord),
        typeof(EmailAccountSettingsRecord),
        typeof(UserVaultProfile),
        typeof(McpServerRecord)
    ];

    public static IReadOnlyList<Type> InternalRuntimeResponseContracts { get; } =
    [
        typeof(ProviderRuntimeConnectionRecord),
        typeof(WebSearchRuntimeConnectionRecord),
        typeof(ToolRunnerExecutionBundle),
        typeof(TelegramAgentRuntimeBindingRecord),
        typeof(TelegramChannelRuntimeRecord),
        typeof(EmailAccountRuntimeRecord)
    ];

    public static IReadOnlyDictionary<Type, IReadOnlySet<string>> AllowedInternalCleartextOutputProperties { get; } =
        new Dictionary<Type, IReadOnlySet<string>>
        {
            [typeof(ProviderRuntimeConnectionRecord)] = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(ProviderRuntimeConnectionRecord.ApiKey)
            },
            [typeof(WebSearchRuntimeConnectionRecord)] = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(WebSearchRuntimeConnectionRecord.TavilyApiKey)
            },
            [typeof(ToolRunnerExecutionBundle)] = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(ToolRunnerExecutionBundle.EnvironmentVariables)
            },
            [typeof(TelegramAgentRuntimeBindingRecord)] = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(TelegramAgentRuntimeBindingRecord.BotToken)
            },
            [typeof(TelegramChannelRuntimeRecord)] = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(TelegramChannelRuntimeRecord.BotToken)
            },
            [typeof(EmailAccountRuntimeRecord)] = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(EmailAccountRuntimeRecord.ImapPassword),
                nameof(EmailAccountRuntimeRecord.SmtpPassword)
            }
        };

    private static readonly Dictionary<(Type EntityType, string PropertyName), (SettingsFieldProtectionClass ProtectionClass, string Notes)> Overrides =
        new()
        {
            [(typeof(ProviderSettingsEntity), nameof(ProviderSettingsEntity.ApiKeyCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Stored as a v2 Data Protection envelope purpose-bound to provider kind and canonical origin; exposed only through Egress' atomic connection endpoint."),
            [(typeof(ProviderSettingsEntity), nameof(ProviderSettingsEntity.BaseUrl))] = (SettingsFieldProtectionClass.SensitivePlaintext, "Stored as plaintext operational metadata. Operators must not embed credentials in provider base URLs."),
            [(typeof(ProviderSettingsEntity), nameof(ProviderSettingsEntity.MonthlyMoneyCap))] = (SettingsFieldProtectionClass.NonSecret, "Stored as plaintext operator budget metadata for Statistics and Settings UI."),
            [(typeof(ProviderSettingsEntity), nameof(ProviderSettingsEntity.MonthlyTokenCap))] = (SettingsFieldProtectionClass.NonSecret, "Stored as plaintext operator budget metadata for Statistics and Settings UI."),
            [(typeof(ProviderSettingsEntity), nameof(ProviderSettingsEntity.ModelPricingJson))] = (SettingsFieldProtectionClass.NonSecret, "Stored as plaintext provider pricing metadata for estimated cost calculation and Settings UI editing."),
            [(typeof(WebSearchSettingsEntity), nameof(WebSearchSettingsEntity.TavilyApiKeyCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted through SettingsSecretProtector; decrypted only for the internal web-search runtime flow."),
            [(typeof(WebSearchSettingsEntity), nameof(WebSearchSettingsEntity.ExternalToolName))] = (SettingsFieldProtectionClass.NonSecret, "Stored as plaintext operator-selected external search tool name."),
            [(typeof(ExternalToolRuntimeConfigEntity), nameof(ExternalToolRuntimeConfigEntity.ValuesJson))] = (SettingsFieldProtectionClass.SensitivePlaintext, "Stored as plaintext non-secret per-tool runtime configuration values projected to environment variables at execution time."),
            [(typeof(ExternalToolRuntimeConfigEntity), nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted through SettingsSecretProtector; decrypted only for the internal external-tool runtime environment endpoint."),
            [(typeof(TelegramChannelSettingsEntity), nameof(TelegramChannelSettingsEntity.BotTokenCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted through SettingsSecretProtector; decrypted only for internal runtime delivery flows."),
            [(typeof(EmailAccountSettingsEntity), nameof(EmailAccountSettingsEntity.ImapPasswordCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted through SettingsSecretProtector; decrypted only for internal email runtime flows."),
            [(typeof(EmailAccountSettingsEntity), nameof(EmailAccountSettingsEntity.SmtpPasswordCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted through SettingsSecretProtector; decrypted only for internal email runtime flows."),
            [(typeof(McpServerEntity), nameof(McpServerEntity.Url))] = (SettingsFieldProtectionClass.SensitivePlaintext, "Stored as plaintext transport metadata. Operators must not embed credentials in MCP server URLs."),
            [(typeof(McpServerEntity), nameof(McpServerEntity.EnvironmentVariablesJson))] = (SettingsFieldProtectionClass.SensitivePlaintext, "Stored as plaintext operator-supplied configuration and returned by the MCP settings API. Do not place long-lived secrets here until MCP env vars gain masked editing and at-rest protection."),
            [(typeof(McpServerEntity), nameof(McpServerEntity.SecretValuesCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted MCP secret values."),
            [(typeof(McpServerEntity), nameof(McpServerEntity.LegacyConfigurationQuarantineCiphertext))] = (SettingsFieldProtectionClass.SecretProtected, "Encrypted non-runtime quarantine for legacy MCP configuration."),
            [(typeof(UserVaultProfileEntity), nameof(UserVaultProfileEntity.InstructionsMarkdown))] = (SettingsFieldProtectionClass.SensitivePlaintext, "Stored as plaintext user-authored vault behavior instructions. Users should not place secrets here.")
        };

    public static IReadOnlyList<SettingsFieldProtectionRecord> GetFieldInventory()
    {
        return PersistedEntityTypes
            .SelectMany(entityType => entityType
                .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Select(property => ToRecord(entityType, property)))
            .OrderBy(record => record.EntityName, StringComparer.Ordinal)
            .ThenBy(record => record.PropertyName, StringComparer.Ordinal)
            .ToArray();
    }

    public static SettingsFieldProtectionRecord GetFieldRecord(Type entityType, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);

        var property = entityType.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
        if (property is null)
        {
            throw new ArgumentOutOfRangeException(nameof(propertyName), $"{entityType.Name}.{propertyName} is not a declared persisted Settings property.");
        }

        return ToRecord(entityType, property);
    }

    public static void AssertProtectionClass(Type entityType, string propertyName, SettingsFieldProtectionClass expectedClass)
    {
        var record = GetFieldRecord(entityType, propertyName);
        if (record.ProtectionClass != expectedClass)
        {
            throw new InvalidOperationException(
                $"Settings field {record.EntityName}.{record.PropertyName} is classified as {record.ProtectionClass}, expected {expectedClass}.");
        }
    }

    private static SettingsFieldProtectionRecord ToRecord(Type entityType, PropertyInfo property)
    {
        if (Overrides.TryGetValue((entityType, property.Name), out var overrideValue))
        {
            return new SettingsFieldProtectionRecord(entityType.Name, property.Name, overrideValue.ProtectionClass, overrideValue.Notes);
        }

        return new SettingsFieldProtectionRecord(
            entityType.Name,
            property.Name,
            SettingsFieldProtectionClass.NonSecret,
            "Non-secret operational or configuration data by Settings classification policy.");
    }
}
