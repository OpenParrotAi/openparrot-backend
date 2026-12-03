namespace OpenParrot.Shared.Security;

/// <summary>
/// Resource capabilities used by delegated user tokens and narrowly scoped
/// runtime service tokens. These replace blanket <c>settings:read</c> and
/// <c>settings:write</c> authority at the Settings boundary.
/// </summary>
public static class OpenParrotCapabilities
{
    public const string ProjectsRead = "projects:read";
    public const string ProjectsWrite = "projects:write";
    public const string ProjectIndexFiles = "project-index:files";
    public const string ProjectEmbed = "project-index:embed";
    public const string VaultRead = "vaults:read";
    public const string VaultWrite = "vaults:write";
    public const string UserProfileRead = "user-profile:read";
    public const string UserProfileWrite = "user-profile:write";
    public const string WorkspacesRead = "workspaces:read";
    public const string WorkspacesWrite = "workspaces:write";
    public const string AgentAssignmentsRead = "agent-assignments:read";
    public const string AgentAssignmentsWrite = "agent-assignments:write";
    public const string AgentMemoryRead = "agent-memory:read";
    public const string AgentMemoryWrite = "agent-memory:write";
    public const string AgentMemoryRuntimeRead = "agent-memory-runtime:read";
    public const string AgentMemoryRuntimeWrite = "agent-memory-runtime:write";
    public const string AgentsRead = "agents:read";
    public const string AgentsWrite = "agents:write";
    public const string AgentRuntimeRead = "agent-runtime:read";
    public const string AgentRuntimeWrite = "agent-runtime:write";
    public const string SkillsRead = "skills:read";
    public const string SkillsWrite = "skills:write";
    public const string SkillsRuntimeRead = "skills-runtime:read";
    public const string SkillsRuntimeWrite = "skills-runtime:write";
    public const string JobsRead = "jobs:read";
    public const string JobsWrite = "jobs:write";
    public const string JobsRuntimeRead = "jobs-runtime:read";
    public const string JobsRuntimeWrite = "jobs-runtime:write";
    public const string JobsRuntimeExecute = "jobs-runtime:execute";
    public const string EmailSettingsRead = "email-settings:read";
    public const string EmailSettingsWrite = "email-settings:write";
    public const string EmailRuntimePoll = "email-runtime:poll";
    public const string EmailRuntimeSend = "email-runtime:send";
    public const string EmailPollingAdvance = "email-polling:advance";
    public const string TelegramSettingsRead = "telegram-settings:read";
    public const string TelegramSettingsWrite = "telegram-settings:write";
    public const string TelegramRuntimePoll = "telegram-runtime:poll";
    public const string TelegramRuntimeSend = "telegram-runtime:send";
    public const string ProviderSettingsRead = "provider-settings:read";
    public const string ProviderSettingsWrite = "provider-settings:write";
    public const string ProviderSettingsRefresh = "provider-settings:refresh";
    public const string BillingCurrencyLock = "billing-currency:lock";
    public const string ProviderPricingRead = "provider-pricing:read";
    public const string ProviderRuntimeRead = "provider-runtime:read";
    public const string ProviderRuntimeUse = "provider-runtime:use";
    public const string EgressProviderDiscover = "egress:provider:discover";
    public const string EgressMcpDiscover = "egress:mcp:discover";
    public const string EgressMcpCall = "egress:mcp:call";
    public const string McpRuntimeUse = "mcp-runtime:use";
    public const string EgressProviderComplete = "egress:provider:complete";
    public const string EgressWebFetch = "egress:web:fetch";
    public const string EgressWebSearch = "egress:web:search";
    public const string EgressEmailPoll = "egress:email:poll";
    public const string EgressEmailSend = "egress:email:send";
    public const string EgressEmailTest = "egress:email:test";
    public const string EgressTelegramPoll = "egress:telegram:poll";
    public const string EgressTelegramSend = "egress:telegram:send";
    public const string EgressTelegramTest = "egress:telegram:test";
    public const string SearchSettingsRead = "search-settings:read";
    public const string SearchSettingsWrite = "search-settings:write";
    public const string SearchRuntimeRead = "search-runtime:read";
    public const string SearchRuntimeUse = "search-runtime:use";
    public const string ToolsRead = "tools:read";
    public const string ToolsWrite = "tools:write";
    public const string ToolsConfigure = "tools:configure";
    public const string ToolSignersManage = "tool-signers:manage";
    public const string ToolsRuntimeRead = "tools-runtime:read";
    public const string ToolsRuntimeUse = "tools-runtime:use";
    public const string ToolRunnerInvoke = "tool-runner:invoke";
    public const string McpServersRead = "mcp-servers:read";
    public const string McpServersWrite = "mcp-servers:write";
    public const string WorkspaceSettingsRead = "workspace-settings:read";
    public const string WorkspaceSettingsWrite = "workspace-settings:write";
    public const string ChatHistorySettingsRead = "chat-history-settings:read";
    public const string ChatHistorySettingsWrite = "chat-history-settings:write";
    public const string ChatHistoryRuntimeRead = "chat-history-runtime:read";
    public const string MonitoringSettingsRead = "monitoring-settings:read";
    public const string MonitoringSettingsWrite = "monitoring-settings:write";
    public const string MonitoringRuntimeRead = "monitoring-runtime:read";
    public const string DeletionImpactRead = "deletion-impact:read";
    public const string WorkflowsRead = "workflows:read";
    public const string WorkflowsWrite = "workflows:write";
    public const string WorkflowsRun = "workflows:run";
    public const string WorkflowsShare = "workflows:share";
    public const string RunsRead = "runs:read";
    public const string RouteAdmin = "route-admin:manage";
    public const string AttachmentReferencesRead = "attachment-references:read";
    public const string UserAttachmentsErase = "user-attachments:erase";
    public const string UserLifecycleRead = "user-lifecycle:read";
    public const string WorkspaceStorageRead = "workspace-storage:read";
    public const string WorkspaceStorageWrite = "workspace-storage:write";
    public const string WorkspaceStorageRuntime = "workspace-storage:runtime";
    public const string SessionMessagesRead = "session-messages:read";
    public const string SessionMessagesWrite = "session-messages:write";
    public const string SessionTasksRead = "session-tasks:read";
    public const string SessionTasksWrite = "session-tasks:write";
    public const string SessionRunsRead = "session-runs:read";
    public const string SessionRunsWrite = "session-runs:write";
    public const string SessionQuestionsRead = "session-questions:read";
    public const string SessionQuestionsWrite = "session-questions:write";
    public const string SessionNotificationsRead = "session-notifications:read";
    public const string SessionNotificationsWrite = "session-notifications:write";
    public const string SessionAuditAppend = "session-audit:append";
    public const string SessionUsageAppend = "session-usage:append";
    public const string SessionUsageAdmin = "session-usage:admin";
    public const string SessionMonitoringIngest = "session-monitoring:ingest";
    public const string SessionMonitoringAdmin = "session-monitoring:admin";
    public const string SessionHistoryRuntime = "session-history:runtime";
    public const string SessionRunAuthorityRead = "session-run-authority:read";

    public static readonly IReadOnlySet<string> DelegatableByConnect = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        VaultRead, VaultWrite, UserProfileRead, UserProfileWrite, WorkspacesRead, WorkspacesWrite,
        AgentAssignmentsRead, AgentAssignmentsWrite,
        AgentMemoryRead, AgentMemoryWrite,
        AgentsRead, AgentsWrite,
        SkillsRead, SkillsWrite,
        JobsRead, JobsWrite,
        EmailSettingsRead, EmailSettingsWrite,
        TelegramSettingsRead, TelegramSettingsWrite,
        ProviderSettingsRead, ProviderSettingsWrite, ProviderSettingsRefresh,
        SearchSettingsRead, SearchSettingsWrite,
        ToolsRead,
        McpServersRead, McpServersWrite,
        WorkspaceSettingsRead, WorkspaceSettingsWrite,
        ChatHistorySettingsRead, ChatHistorySettingsWrite,
        MonitoringSettingsRead, MonitoringSettingsWrite,
        DeletionImpactRead,
        WorkflowsRead, WorkflowsWrite, WorkflowsRun, WorkflowsShare,
        RunsRead, RouteAdmin,
        WorkspaceStorageRead, WorkspaceStorageWrite,
        SessionMessagesRead, SessionMessagesWrite,
        SessionTasksRead, SessionTasksWrite,
        SessionRunsRead, SessionQuestionsRead, SessionQuestionsWrite,
        SessionNotificationsRead, SessionNotificationsWrite,
        SessionUsageAdmin, SessionMonitoringAdmin
    };

    public static readonly IReadOnlySet<string> DelegatableByRoute = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        AgentMemoryRuntimeRead, AgentMemoryRuntimeWrite,
        AgentRuntimeRead, AgentRuntimeWrite,
        SkillsRuntimeRead, SkillsRuntimeWrite,
        JobsRuntimeRead, JobsRuntimeWrite, JobsRuntimeExecute,
        ProviderRuntimeRead,
        SearchRuntimeRead,
        ToolsRuntimeRead,
        EmailRuntimeSend, TelegramRuntimeSend,
        VaultRead,
        WorkspaceStorageRuntime
    };

    public static IReadOnlySet<string> DelegatableBy(string serviceName) => serviceName.ToLowerInvariant() switch
    {
        OpenParrotServicePrincipals.Connect => DelegatableByConnect,
        OpenParrotServicePrincipals.Route => DelegatableByRoute,
        _ => Empty
    };

    private static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}
