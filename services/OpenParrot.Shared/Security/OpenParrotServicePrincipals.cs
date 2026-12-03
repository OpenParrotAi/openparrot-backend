using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Security;

public static class OpenParrotServicePrincipals
{
    // Principal name assigned to the explicitly enabled shared internal API key.
    public const string LegacyInternal = "internal";
    public const string Connect = "connect";
    public const string Route = "route";
    public const string Session = "session";
    public const string Settings = "settings";
    public const string Identity = "identity";
    public const string Monitor = "monitor";
    public const string Egress = "egress";
    public const string ToolRunner = "tool-runner";
    public const string Workspace = "workspace";
    public const string Traefik = "traefik";

    private static readonly IReadOnlyDictionary<string, string[]> DefaultScopeMap = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        [Connect] =
        [
            OpenParrotCapabilities.ProjectsRead, OpenParrotCapabilities.ProjectsWrite,
            OpenParrotSecurity.ScopeRouteRead,
            OpenParrotSecurity.ScopeRouteWrite,
            OpenParrotSecurity.ScopeSessionsRead,
            OpenParrotSecurity.ScopeSessionsWrite,
            OpenParrotSecurity.ScopeTasksRead,
            OpenParrotSecurity.ScopeTasksWrite,
            OpenParrotSecurity.ScopeIdentityRead,
            OpenParrotCapabilities.UserLifecycleRead,
            OpenParrotSecurity.ScopeIdentityWrite,
            OpenParrotCapabilities.AgentRuntimeRead,
            OpenParrotCapabilities.EmailSettingsRead,
            OpenParrotCapabilities.TelegramSettingsRead,
            OpenParrotCapabilities.TelegramRuntimePoll,
            OpenParrotCapabilities.TelegramRuntimeSend,
            OpenParrotCapabilities.EmailRuntimePoll,
            OpenParrotCapabilities.EmailRuntimeSend,
            OpenParrotCapabilities.EmailPollingAdvance,
            OpenParrotCapabilities.EgressEmailPoll,
            OpenParrotCapabilities.EgressEmailSend,
            OpenParrotCapabilities.EgressEmailTest,
            OpenParrotCapabilities.EgressTelegramPoll,
            OpenParrotCapabilities.EgressTelegramSend,
            OpenParrotCapabilities.EgressTelegramTest,
            OpenParrotCapabilities.RunsRead,
            OpenParrotCapabilities.AttachmentReferencesRead,
            OpenParrotCapabilities.WorkspaceStorageRead,
            OpenParrotCapabilities.WorkspaceStorageWrite,
            OpenParrotCapabilities.SessionMessagesRead,
            OpenParrotCapabilities.SessionMessagesWrite,
            OpenParrotCapabilities.SessionTasksRead,
            OpenParrotCapabilities.SessionTasksWrite,
            OpenParrotCapabilities.SessionRunsRead,
            OpenParrotCapabilities.SessionQuestionsRead,
            OpenParrotCapabilities.SessionQuestionsWrite,
            OpenParrotCapabilities.SessionNotificationsRead,
            OpenParrotCapabilities.SessionNotificationsWrite,
            OpenParrotCapabilities.SessionAuditAppend,
            OpenParrotCapabilities.SessionUsageAdmin,
            OpenParrotCapabilities.SessionMonitoringAdmin
        ],
        [Route] =
        [
            OpenParrotCapabilities.UserLifecycleRead,
            OpenParrotCapabilities.ProjectsRead, OpenParrotCapabilities.ProjectsWrite,
            // Standalone agent delegation deliberately re-enters through the authenticated
            // /api/route endpoint so it retains normal idempotency and audit behavior.
            OpenParrotSecurity.ScopeRouteWrite,
            OpenParrotSecurity.ScopeSessionsRead,
            OpenParrotSecurity.ScopeSessionsWrite,
            OpenParrotSecurity.ScopeAuditWrite,
            OpenParrotSecurity.ScopeTelegramOutbound,
            OpenParrotSecurity.ScopeEmailOutbound,
            OpenParrotCapabilities.AgentRuntimeRead,
            OpenParrotCapabilities.AgentRuntimeWrite,
            OpenParrotCapabilities.AgentMemoryRuntimeRead,
            OpenParrotCapabilities.AgentMemoryRuntimeWrite,
            OpenParrotCapabilities.SkillsRuntimeRead,
            OpenParrotCapabilities.SkillsRuntimeWrite,
            OpenParrotCapabilities.JobsRuntimeRead,
            OpenParrotCapabilities.JobsRuntimeWrite,
            OpenParrotCapabilities.JobsRuntimeExecute,
            OpenParrotCapabilities.ProviderRuntimeRead,
            OpenParrotCapabilities.BillingCurrencyLock,
            OpenParrotCapabilities.SearchRuntimeRead,
            OpenParrotCapabilities.ToolsRuntimeRead,
            OpenParrotCapabilities.TelegramRuntimeSend,
            OpenParrotCapabilities.EmailRuntimeSend,
            OpenParrotCapabilities.ChatHistoryRuntimeRead,
            OpenParrotCapabilities.EgressProviderComplete,
            OpenParrotCapabilities.EgressMcpCall,
            OpenParrotCapabilities.EgressWebFetch,
            OpenParrotCapabilities.EgressWebSearch,
            OpenParrotCapabilities.EgressEmailSend,
            OpenParrotCapabilities.EgressTelegramSend,
            OpenParrotCapabilities.VaultRead,
            OpenParrotCapabilities.WorkspaceStorageRuntime,
            OpenParrotCapabilities.WorkspaceStorageRead,
            OpenParrotCapabilities.WorkspaceStorageWrite,
            OpenParrotCapabilities.SessionMessagesRead,
            OpenParrotCapabilities.SessionMessagesWrite,
            OpenParrotCapabilities.SessionTasksRead,
            OpenParrotCapabilities.SessionTasksWrite,
            OpenParrotCapabilities.SessionRunsRead,
            OpenParrotCapabilities.SessionRunsWrite,
            OpenParrotCapabilities.SessionQuestionsRead,
            OpenParrotCapabilities.SessionQuestionsWrite,
            OpenParrotCapabilities.SessionNotificationsWrite,
            OpenParrotCapabilities.SessionAuditAppend,
            OpenParrotCapabilities.SessionUsageAppend,
            OpenParrotCapabilities.SessionHistoryRuntime
        ],
        [Session] = [OpenParrotCapabilities.BillingCurrencyLock, OpenParrotCapabilities.MonitoringRuntimeRead, OpenParrotCapabilities.ProviderPricingRead],
        [Settings] = [OpenParrotCapabilities.ProjectIndexFiles, OpenParrotCapabilities.ProjectEmbed, OpenParrotCapabilities.EgressProviderDiscover, OpenParrotCapabilities.EgressMcpDiscover, OpenParrotCapabilities.SessionAuditAppend],
        [Identity] =
        [
            OpenParrotCapabilities.UserAttachmentsErase,
            OpenParrotCapabilities.SessionAuditAppend,
            OpenParrotSecurity.ScopeSessionsWrite,
            OpenParrotSecurity.ScopeSettingsWrite,
            OpenParrotSecurity.ScopeRouteWrite,
            OpenParrotCapabilities.WorkspaceStorageWrite
        ],
        [Monitor] = [OpenParrotCapabilities.MonitoringRuntimeRead, OpenParrotSecurity.ScopeMonitoringWrite, OpenParrotCapabilities.SessionMonitoringIngest],
        [Egress] =
        [
            OpenParrotCapabilities.ProjectsRead,
            OpenParrotCapabilities.ProviderRuntimeUse,
            OpenParrotCapabilities.McpRuntimeUse,
            OpenParrotCapabilities.SearchRuntimeUse,
            OpenParrotCapabilities.EmailRuntimePoll,
            OpenParrotCapabilities.EmailRuntimeSend,
            OpenParrotCapabilities.EmailPollingAdvance,
            OpenParrotCapabilities.TelegramRuntimePoll,
            OpenParrotCapabilities.TelegramRuntimeSend
        ],
        [Workspace] =
        [
            OpenParrotCapabilities.ProjectsWrite,
            OpenParrotCapabilities.AgentRuntimeRead,
            OpenParrotCapabilities.SessionRunAuthorityRead,
            OpenParrotCapabilities.WorkspacesRead,
            OpenParrotCapabilities.VaultRead,
            OpenParrotCapabilities.AgentAssignmentsRead
        ]
    };

    public static IReadOnlyList<string> All =>
    [
        Connect,
        Route,
        Session,
        Settings,
        Identity,
        Monitor,
        Egress,
        Workspace
    ];

    /// <summary>
    /// Identities accepted at the internal TLS layer. Traefik terminates public
    /// TLS and forwards to Connect over mTLS, but it is never issued an internal
    /// service token.
    /// </summary>
    public static IReadOnlyList<string> CertificateIdentities =>
    [
        .. All,
        Traefik
    ];

    public static string Scopes(IConfiguration config, string serviceName)
    {
        if (!NativeExternalTools.IsAvailable && string.Equals(serviceName, ToolRunner, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        var configured = config[$"OpenParrot:Security:Services:{serviceName}:Scopes"]
            ?? config[$"OpenParrot:Security:ServiceScopes:{serviceName}"];

        if (!string.IsNullOrWhiteSpace(configured))
        {
            return string.Join(',', configured.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(scope => NativeExternalTools.IsAvailable || !new[]
                {
                    OpenParrotCapabilities.ToolsWrite,
                    OpenParrotCapabilities.ToolsConfigure,
                    OpenParrotCapabilities.ToolSignersManage,
                    OpenParrotCapabilities.ToolRunnerInvoke,
                    OpenParrotCapabilities.ToolsRuntimeUse
                }.Contains(scope.Replace('.', ':'), StringComparer.OrdinalIgnoreCase)));
        }

        return DefaultScopeMap.TryGetValue(serviceName, out var scopes)
            ? string.Join(',', scopes)
            : string.Empty;
    }

    public static IReadOnlyList<string> CertificateNames(string serviceName)
    {
        return
        [
            serviceName,
            $"openparrot-{serviceName}",
            $"openparrotai-{serviceName}"
        ];
    }

    public static string? ResolveFromCertificateName(string? certificateName)
    {
        if (string.IsNullOrWhiteSpace(certificateName))
        {
            return null;
        }

        var normalized = certificateName.Trim();
        foreach (var serviceName in CertificateIdentities)
        {
            if (CertificateNames(serviceName).Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                return serviceName;
            }
        }

        return null;
    }

    public static string CertificateFileName(string serviceName)
    {
        return string.Equals(serviceName, Traefik, StringComparison.OrdinalIgnoreCase)
            ? "traefik-client"
            : serviceName;
    }
}
