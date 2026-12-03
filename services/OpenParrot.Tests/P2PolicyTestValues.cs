using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Configuration;
using OpenParrot.Egress.Services;
using OpenParrot.Session.Services;
using IdentityAuthRateLimitPolicies = OpenParrot.Identity.Services.AuthRateLimitPolicies;
using System.Text.Json;

namespace OpenParrot.Tests;

internal static class P2PolicyTestValues
{
    public static string ExamplePolicyPath
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "services", "OpenParrot.slnx")))
                directory = directory.Parent;
            return Path.Combine(
                directory?.FullName ?? throw new InvalidOperationException("Repository root not found."),
                "deployments", "common", "operations", "openparrot-policy.example.json");
        }
    }

    public static IReadOnlyDictionary<string, string?> ExamplePolicySettings()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(ExamplePolicyPath));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        Flatten(document.RootElement, string.Empty, values);
        return values;
    }

    private static void Flatten(JsonElement element, string prefix, IDictionary<string, string?> values)
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}:{property.Name}";
            if (property.Value.ValueKind == JsonValueKind.Object) Flatten(property.Value, key, values);
            else values[key] = property.Value.ToString();
        }
    }

    public static Dictionary<string, string?> AuthRateLimitSettings()
    {
        var values = new Dictionary<string, string?>();
        foreach (var name in new[]
                 {
                     IdentityAuthRateLimitPolicies.LoginSource,
                     IdentityAuthRateLimitPolicies.LoginSourceAccount,
                     IdentityAuthRateLimitPolicies.PasswordResetRequestSource,
                     IdentityAuthRateLimitPolicies.PasswordResetRequestAccount,
                     IdentityAuthRateLimitPolicies.PasswordResetRedeemSource,
                     IdentityAuthRateLimitPolicies.PasswordResetRedeemToken,
                     IdentityAuthRateLimitPolicies.RefreshSource,
                     IdentityAuthRateLimitPolicies.RefreshToken
                 })
        {
            var prefix = $"OpenParrot:Identity:AuthRateLimits:Policies:{name}";
            values[$"{prefix}:BurstLimit"] = "5";
            values[$"{prefix}:BurstWindowSeconds"] = "60";
            values[$"{prefix}:SustainedLimit"] = "30";
            values[$"{prefix}:SustainedWindowSeconds"] = "3600";
        }
        return values;
    }

    public static Dictionary<string, string?> ToolRunnerSettings() => new()
    {
        ["OpenParrot:Limits:Tools:Runner:EnvelopeBytes"] = "4194304",
        ["OpenParrot:Limits:Tools:Runner:InputArchiveBytes"] = "33554432",
        ["OpenParrot:Limits:Tools:Runner:OutputArchiveBytes"] = "33554432",
        ["OpenParrot:Limits:Tools:Runner:ResultJsonBytes"] = "16777216",
        ["OpenParrot:Limits:Tools:Runner:ResponseEnvelopeBytes"] = "50331648",
        ["OpenParrot:Limits:Tools:Runner:MultipartOverheadBytes"] = "1048576",
        ["OpenParrot:Limits:Tools:Runner:ArchiveEntryCount"] = "512",
        ["OpenParrot:Limits:Tools:Runner:ArchiveExpandedBytes"] = "134217728",
        ["OpenParrot:Limits:Tools:Runner:ArchiveBufferBytes"] = "65536",
        ["OpenParrot:Limits:Tools:Runner:DefaultRetainedOutputBytes"] = "65536",
        ["OpenParrot:Limits:Tools:Runner:MaximumRetainedOutputBytes"] = "1048576",
        ["OpenParrot:Limits:Tools:Runner:MaximumEmittedOutputBytes"] = "16777216",
        ["OpenParrot:Limits:Tools:Runner:MaximumEnvironmentBytes"] = "1048576",
        ["OpenParrot:Limits:Tools:Runner:MaximumArgumentCount"] = "1024",
        ["OpenParrot:Limits:Tools:Runner:MaximumArgumentBytes"] = "4194304",
        ["OpenParrot:Limits:Tools:Runner:MaximumConcurrency"] = "4",
        ["OpenParrot:Limits:Tools:Runner:RetainedExecutionCount"] = "100000",
        ["OpenParrot:Limits:Tools:Runner:RetainedExecutionCountCeiling"] = "1000000",
        ["OpenParrot:Limits:Tools:Runner:StateFileBytes"] = "4096",
        ["OpenParrot:Limits:Tools:Runner:FailureCodeCharacters"] = "128",
        ["OpenParrot:Limits:Tools:Runner:SafeMessageCharacters"] = "1024"
    };

    public static IConfiguration ToolRunnerConfiguration(IReadOnlyDictionary<string, string?>? extra = null)
    {
        var values = ToolRunnerSettings();
        if (extra is not null)
        {
            foreach (var pair in extra) values[pair.Key] = pair.Value;
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    public static OpenParrotToolRunnerPolicyOptions ToolRunnerPolicy() => new(ToolRunnerConfiguration());

    public static OpenParrotCapacityPolicyOptions CapacityPolicy(IReadOnlyDictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["OpenParrot:Limits:Http:AuthBodyBytes"] = "16384",
            ["OpenParrot:Limits:Http:AuthBodyCeilingBytes"] = "65536",
            ["OpenParrot:Limits:Http:JsonBodyBytes"] = "1048576",
            ["OpenParrot:Limits:Http:JsonBodyCeilingBytes"] = "4194304",
            ["OpenParrot:Limits:Http:ApiResponseBytes"] = "4194304",
            ["OpenParrot:Limits:Http:ApiResponseCeilingBytes"] = "16777216",
            ["OpenParrot:Limits:Http:ExternalErrorBodyBytes"] = "16384",
            ["OpenParrot:Limits:Attachments:Count"] = "8",
            ["OpenParrot:Limits:Attachments:CountCeiling"] = "32",
            ["OpenParrot:Limits:Attachments:PerItemBytes"] = "16777216",
            ["OpenParrot:Limits:Attachments:PerItemCeilingBytes"] = "67108864",
            ["OpenParrot:Limits:Attachments:DecodedTotalBytes"] = "25165824",
            ["OpenParrot:Limits:Attachments:DecodedTotalCeilingBytes"] = "100663296",
            ["OpenParrot:Limits:Attachments:PerUserBytes"] = "524288000",
            ["OpenParrot:Limits:Attachments:PerUserCeilingBytes"] = "5368709120",
            ["OpenParrot:Limits:Tools:VisibleTextBytes"] = "1048576",
            ["OpenParrot:Limits:Tools:VisibleTextCeilingBytes"] = "4194304",
            ["OpenParrot:Limits:Tools:WorkspacePreviewBytes"] = "131072",
            ["OpenParrot:Limits:Tools:WorkspaceSearchFileBytes"] = "1048576",
            ["OpenParrot:Limits:Tools:WorkspaceImportTextBytes"] = "1048576",
            ["OpenParrot:Limits:Tools:WorkspaceSearchCandidateCount"] = "10000",
            ["OpenParrot:Limits:Storage:PerUserWorkspaceBytes"] = "1073741824",
            ["OpenParrot:Limits:Storage:PerUserWorkspaceCeilingBytes"] = "10737418240",
            ["OpenParrot:Limits:Storage:WarningPercent"] = "80",
            ["OpenParrot:Limits:Storage:CriticalPercent"] = "90",
            ["OpenParrot:Limits:Storage:GlobalWriteReservePercent"] = "1",
            ["OpenParrot:Limits:Storage:GlobalWriteReserveBytes"] = "1",
            ["OpenParrot:Limits:Storage:GlobalFreeAlertPercent"] = "20"
        };
        if (extra is not null)
        {
            foreach (var pair in extra) values[pair.Key] = pair.Value;
        }
        return new OpenParrotCapacityPolicyOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    public static EgressPolicyOptions EgressPolicy() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OpenParrot:Limits:Egress:RequestBodyBytes"] = "33554432",
        ["OpenParrot:Limits:Egress:ErrorBodyBytes"] = "16384",
        ["OpenParrot:Limits:Egress:ProviderBodyBytes"] = "16777216",
        ["OpenParrot:Limits:Egress:DiscoveryBodyBytes"] = "4194304",
        ["OpenParrot:Limits:Egress:WebFetchBodyBytes"] = "262144",
        ["OpenParrot:Limits:Egress:WebFetchRedirectLimit"] = "5",
        ["OpenParrot:Limits:Egress:WebFetchTimeoutSeconds"] = "30",
        ["OpenParrot:Limits:Egress:ConnectTimeoutSeconds"] = "10",
        ["OpenParrot:Limits:Egress:MaximumResponseHeadersKiB"] = "64",
        ["OpenParrot:Limits:Egress:MaximumConnectionsPerServer"] = "32",
        ["OpenParrot:Limits:Egress:PooledConnectionLifetimeSeconds"] = "60",
        ["OpenParrot:Limits:Egress:PooledConnectionIdleSeconds"] = "30",
        ["OpenParrot:Limits:Egress:EmailAttachmentBytes"] = "16777216",
        ["OpenParrot:Limits:Egress:EmailMessageBytes"] = "25165824",
        ["OpenParrot:Limits:Egress:TelegramApiBodyBytes"] = "8388608",
        ["OpenParrot:Limits:Egress:TelegramFileBodyBytes"] = "20971520",
        ["OpenParrot:Limits:Egress:TelegramAttachmentBytes"] = "16777216"
    }).Build());

    public static SessionPolicyOptions SessionPolicy() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OpenParrot:Session:QueryLimits:DefaultPageSize"] = "50",
        ["OpenParrot:Session:QueryLimits:MaximumPageSize"] = "200",
        ["OpenParrot:Session:QueryLimits:MaximumStatisticsRangeDays"] = "730",
        ["OpenParrot:Session:UsageValidation:MaximumInputTokens"] = "10000000",
        ["OpenParrot:Session:UsageValidation:MaximumOutputTokens"] = "10000000",
        ["OpenParrot:Session:UsageValidation:MaximumEstimatedCost"] = "10000",
        ["OpenParrot:Session:UsageValidation:MaximumUsageIdLength"] = "64",
        ["OpenParrot:Session:UsageValidation:MaximumProviderLength"] = "64",
        ["OpenParrot:Session:UsageValidation:MaximumModelLength"] = "128",
        ["OpenParrot:Session:UsageValidation:OccurrencePastAllowanceMinutes"] = "1440",
        ["OpenParrot:Session:UsageValidation:OccurrenceFutureAllowanceMinutes"] = "5",
        ["OpenParrot:Retention:Session:TerminalContentDays"] = "7",
        ["OpenParrot:Retention:Session:ResolvedStateDays"] = "30",
        ["OpenParrot:Retention:Session:AuditDays"] = "90",
        ["OpenParrot:Retention:Session:UsageDays"] = "730",
        ["OpenParrot:Retention:Session:MonitoringHours"] = "48",
        ["OpenParrot:Retention:Session:CleanupIntervalSeconds"] = "3600",
        ["OpenParrot:Retention:Session:CleanupBatchSize"] = "1000"
    }).Build());

    public static TimeProvider TimeProviderAt(DateTimeOffset now) => new FixedTimeProvider(now);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
