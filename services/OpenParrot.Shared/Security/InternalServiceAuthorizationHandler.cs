using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Http;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Security;

public sealed class InternalServiceAuthorizationHandler : DelegatingHandler
{
    // Identity serializes enum values such as the delegated role as strings.
    private static readonly JsonSerializerOptions IdentityJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IConfiguration _config;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly HttpClient _identityClient;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CachedServiceToken> _cachedTokens = new(StringComparer.OrdinalIgnoreCase);

    public InternalServiceAuthorizationHandler(IConfiguration config, IHostEnvironment hostEnvironment)
        : this(config, hostEnvironment, null)
    {
    }

    public InternalServiceAuthorizationHandler(
        IConfiguration config,
        IHostEnvironment hostEnvironment,
        IHttpContextAccessor? httpContextAccessor)
    {
        _config = config;
        _hostEnvironment = hostEnvironment;
        _httpContextAccessor = httpContextAccessor;
        _identityClient = new HttpClient(OpenParrotInternalMeshTls.CreatePrimaryHandler(config), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(config.GetValue<int?>("OpenParrot:InternalAuthenticationTimeoutSeconds") ?? 10, 1, 60))
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Both HTTP requests and the token cache must use the same certificate,
        // even if the host publishes a new generation during token exchange.
        using var generation = MeshCertificateGeneration.Pin(_config);
        if (request.Headers.Authorization is null
            && !request.Headers.Contains(OpenParrotSecurity.ApiKeyHeader))
        {
            using var authenticationBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            authenticationBudget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_config.GetValue<int?>("OpenParrot:InternalAuthenticationTimeoutSeconds") ?? 10, 1, 60)));
            if (!OpenParrotInternalMeshTls.Enabled(_config))
            {
                if (OpenParrotSecurity.AllowLegacyInternalApiKey(_config, _hostEnvironment))
                {
                    request.Headers.Add(OpenParrotSecurity.ApiKeyHeader, OpenParrotSecurity.InternalApiKey(_config));
                }
                else
                {
                    throw new InvalidOperationException("Internal service credentials are not configured and legacy internal API key fallback is disabled.");
                }
            }
            else
            {
                var currentContext = _httpContextAccessor?.HttpContext;
                var target = ResolveTargetService(request.RequestUri);
                var subjectToken = GetSubjectToken(currentContext);
                var capabilities = ResolveDelegatedCapabilities(request, currentContext);
                string? token;
                if (target is not null
                    && !string.IsNullOrWhiteSpace(subjectToken)
                    && capabilities.Count > 0)
                {
                    token = await ExchangeDelegatedTokenAsync(
                        subjectToken,
                        target.Service,
                        capabilities,
                        request.RequestUri,
                        authenticationBudget.Token);
                }
                else
                {
                    if (target is null)
                    {
                        throw new InvalidOperationException($"Internal request destination '{request.RequestUri}' is not a configured OpenParrot service origin.");
                    }
                    token = await TryGetAccessTokenAsync(target.Service, target.Origin + generation?.Version, authenticationBudget.Token);
                }
                if (!string.IsNullOrWhiteSpace(token))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
                else if (OpenParrotSecurity.AllowLegacyInternalApiKey(_config, _hostEnvironment))
                {
                    request.Headers.Add(OpenParrotSecurity.ApiKeyHeader, OpenParrotSecurity.InternalApiKey(_config));
                }
                else
                {
                    throw new InvalidOperationException("Internal service credentials are not configured and legacy internal API key fallback is disabled.");
                }
            }
        }

        return await base.SendAsync(request, cancellationToken);
    }

    private async Task<string> ExchangeDelegatedTokenAsync(
        string subjectToken,
        string targetAudience,
        IReadOnlyList<string> capabilities,
        Uri? targetUri,
        CancellationToken cancellationToken)
    {
        var resources = ResolveResources(targetUri);
        using var response = await _identityClient.PostAsJsonAsync(
            OpenParrotSecurity.BuildInternalTokenExchangeEndpoint(_config),
            new InternalTokenExchangeRequest(
                subjectToken,
                targetAudience,
                capabilities,
                UserId: resources.userId,
                AgentId: resources.agentId,
                RunId: resources.runId,
                WorkspaceId: resources.workspaceId),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Delegated token exchange failed with status {(int)response.StatusCode}: {body}");
        }

        var token = await response.Content.ReadFromJsonAsync<InternalTokenExchangeResponse>(IdentityJsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Delegated token exchange response was empty.");
        return token.AccessToken;
    }

    private async Task<string?> TryGetAccessTokenAsync(
        string targetAudience,
        string destinationOrigin,
        CancellationToken cancellationToken)
    {
        if (_cachedTokens.TryGetValue(destinationOrigin, out var cached)
            && cached.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
        {
            return cached.AccessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedTokens.TryGetValue(destinationOrigin, out cached)
                && cached.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30))
            {
                return cached.AccessToken;
            }

            using var response = await _identityClient.PostAsJsonAsync(
                OpenParrotSecurity.BuildInternalTokenEndpoint(_config),
                new InternalServiceTokenRequest(targetAudience),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new InvalidOperationException($"Internal token request failed with status {(int)response.StatusCode}: {body}");
            }

            var token = await response.Content.ReadFromJsonAsync<InternalServiceTokenResponse>(cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("Internal token response was empty.");

            if (!string.Equals(token.Audience, targetAudience, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Identity returned an internal token for an unexpected audience.");
            }

            _cachedTokens[destinationOrigin] = new CachedServiceToken(token.AccessToken, token.ExpiresAt);
            return token.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static string? GetSubjectToken(HttpContext? context)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsDelegated)
        {
            return null;
        }

        var authorization = context?.Request.Headers.Authorization.ToString();
        return authorization is not null && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization["Bearer ".Length..].Trim()
            : null;
    }

    private ResolvedDestination? ResolveTargetService(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return null;
        }

        ResolvedDestination? match = null;
        foreach (var candidate in ServiceOrigins())
        {
            if (Uri.TryCreate(candidate.BaseUrl, UriKind.Absolute, out var configured)
                && string.Equals(uri.Scheme, configured.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(uri.Host, configured.Host, StringComparison.OrdinalIgnoreCase)
                && uri.Port == configured.Port)
            {
                if (match is not null && !string.Equals(match.Service, candidate.Service, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Internal request destination '{uri}' matches more than one configured service origin.");
                }
                match = new ResolvedDestination(
                    candidate.Service,
                    configured.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
            }
        }

        return match;
    }

    private IEnumerable<(string Service, string BaseUrl)> ServiceOrigins()
    {
        foreach (var (service, key) in new[]
        {
            (OpenParrotServicePrincipals.Connect, "OpenParrot:ConnectBaseUrl"),
            (OpenParrotServicePrincipals.Route, "OpenParrot:RouteBaseUrl"),
            (OpenParrotServicePrincipals.Session, "OpenParrot:SessionBaseUrl"),
            (OpenParrotServicePrincipals.Settings, "OpenParrot:SettingsBaseUrl"),
            (OpenParrotServicePrincipals.Identity, "OpenParrot:IdentityBaseUrl"),
            (OpenParrotServicePrincipals.Egress, "OpenParrot:EgressBaseUrl"),
            (OpenParrotServicePrincipals.ToolRunner, "OpenParrot:ToolRunnerBaseUrl"),
            (OpenParrotServicePrincipals.Workspace, "OpenParrot:WorkspaceBaseUrl")
        })
        {
            var baseUrl = _config[key];
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                yield return (service, baseUrl);
            }
        }
    }

    private sealed record CachedServiceToken(string AccessToken, DateTimeOffset ExpiresAt);
    private sealed record ResolvedDestination(string Service, string Origin);

    private static IReadOnlyList<string> ResolveDelegatedCapabilities(HttpRequestMessage request, HttpContext? currentContext)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var write = request.Method != HttpMethod.Get && request.Method != HttpMethod.Head;

        // Project APIs authenticate the named service and derive the owner at Connect/Route.
        // Do not accidentally delegate a Vault capability for these user-prefixed routes.
        if (path.StartsWith("/api/settings/project-embeddings", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/settings/users/", StringComparison.OrdinalIgnoreCase) && path.Contains("/projects", StringComparison.OrdinalIgnoreCase)) return [];
        if (path.StartsWith("/api/route/plan-templates", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Contains("/shares", StringComparison.OrdinalIgnoreCase))
            {
                return [OpenParrotCapabilities.WorkflowsShare];
            }
            if (path.EndsWith("/run", StringComparison.OrdinalIgnoreCase))
            {
                return [OpenParrotCapabilities.WorkflowsRun];
            }
            return [write ? OpenParrotCapabilities.WorkflowsWrite : OpenParrotCapabilities.WorkflowsRead];
        }
        if (path.StartsWith("/api/route/runs", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (request.Method == HttpMethod.Post
                && segments is ["api", "route", "runs", _, "questions", _, "answer" or "dismiss" or "cancel-run"])
            {
                // Connect validates the question's owner, agent, channel and run
                // before forwarding. These Route mutations require its service
                // credentials; a delegated runs:read token cannot resolve them.
                return [];
            }
            return [OpenParrotCapabilities.RunsRead];
        }
        if (path.StartsWith("/api/route/dead-letters", StringComparison.OrdinalIgnoreCase))
        {
            return [OpenParrotCapabilities.RouteAdmin];
        }
        if (path.StartsWith("/api/route/plans", StringComparison.OrdinalIgnoreCase))
        {
            return currentContext?.Request.Path.StartsWithSegments("/api/admin") == true
                ? [OpenParrotCapabilities.RouteAdmin]
                : [write ? OpenParrotCapabilities.WorkflowsRun : OpenParrotCapabilities.WorkflowsRead];
        }
        if (path.StartsWith("/api/route/workflow-results", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.WorkspacesWrite : OpenParrotCapabilities.WorkspacesRead];
        }
        if (path.StartsWith("/api/workspace", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.WorkspaceStorageWrite : OpenParrotCapabilities.WorkspaceStorageRead];
        }
        if (path.StartsWith("/api/messages", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SessionMessagesWrite : OpenParrotCapabilities.SessionMessagesRead];
        }
        if (path.StartsWith("/api/tasks", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SessionTasksWrite : OpenParrotCapabilities.SessionTasksRead];
        }
        if (path.StartsWith("/api/runs", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SessionRunsWrite : OpenParrotCapabilities.SessionRunsRead];
        }
        if (path.StartsWith("/api/questions", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SessionQuestionsWrite : OpenParrotCapabilities.SessionQuestionsRead];
        }
        if (path.StartsWith("/api/notifications", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SessionNotificationsWrite : OpenParrotCapabilities.SessionNotificationsRead];
        }
        if (path.StartsWith("/api/usage-limits", StringComparison.OrdinalIgnoreCase))
        {
            return [OpenParrotCapabilities.SessionUsageAdmin];
        }
        if (path.StartsWith("/api/statistics", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/monitoring", StringComparison.OrdinalIgnoreCase))
        {
            return [OpenParrotCapabilities.SessionMonitoringAdmin];
        }
        if (!path.StartsWith("/api/settings", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (path.Contains("/deletion-impact", StringComparison.OrdinalIgnoreCase))
        {
            return [OpenParrotCapabilities.DeletionImpactRead];
        }
        if (path.StartsWith("/api/settings/users/", StringComparison.OrdinalIgnoreCase))
        {
            if (path.EndsWith("/localization", StringComparison.OrdinalIgnoreCase))
                return [write ? OpenParrotCapabilities.UserProfileWrite : OpenParrotCapabilities.UserProfileRead];
            if (path.Contains("/memory", StringComparison.OrdinalIgnoreCase))
            {
                return [write ? OpenParrotCapabilities.AgentMemoryWrite : OpenParrotCapabilities.AgentMemoryRead];
            }
            if (path.EndsWith("/agents", StringComparison.OrdinalIgnoreCase))
            {
                return [write ? OpenParrotCapabilities.AgentAssignmentsWrite : OpenParrotCapabilities.AgentAssignmentsRead];
            }
            if (path.Contains("/workspaces", StringComparison.OrdinalIgnoreCase))
            {
                return [write ? OpenParrotCapabilities.WorkspacesWrite : OpenParrotCapabilities.WorkspacesRead];
            }
            return [write ? OpenParrotCapabilities.VaultWrite : OpenParrotCapabilities.VaultRead];
        }
        if (path.StartsWith("/api/settings/agents", StringComparison.OrdinalIgnoreCase))
        {
            // Channel bindings belong to the agent. Channel account settings
            // live separately under /api/settings/channels.
            if (path.Contains("/memory", StringComparison.OrdinalIgnoreCase))
            {
                return [write ? OpenParrotCapabilities.AgentMemoryWrite : OpenParrotCapabilities.AgentMemoryRead];
            }
            return [write ? OpenParrotCapabilities.AgentsWrite : OpenParrotCapabilities.AgentsRead];
        }
        if (path.StartsWith("/api/settings/jobs", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.JobsWrite : OpenParrotCapabilities.JobsRead];
        }
        if (path.StartsWith("/api/settings/skills", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SkillsWrite : OpenParrotCapabilities.SkillsRead];
        }
        if (path.StartsWith("/api/settings/channels/email", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.EmailSettingsWrite : OpenParrotCapabilities.EmailSettingsRead];
        }
        if (path.StartsWith("/api/settings/channels/telegram", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.TelegramSettingsWrite : OpenParrotCapabilities.TelegramSettingsRead];
        }
        if (path.Equals("/api/settings/billing-currency", StringComparison.OrdinalIgnoreCase))
            return [write ? OpenParrotCapabilities.ProviderSettingsWrite : OpenParrotCapabilities.ProviderSettingsRead];
        if (path.StartsWith("/api/settings/providers", StringComparison.OrdinalIgnoreCase))
        {
            return [path.EndsWith("/refresh-models", StringComparison.OrdinalIgnoreCase)
                ? OpenParrotCapabilities.ProviderSettingsRefresh
                : write ? OpenParrotCapabilities.ProviderSettingsWrite : OpenParrotCapabilities.ProviderSettingsRead];
        }
        if (path.StartsWith("/api/settings/search", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.SearchSettingsWrite : OpenParrotCapabilities.SearchSettingsRead];
        }
        if (path.StartsWith("/api/settings/mcp-servers", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.McpServersWrite : OpenParrotCapabilities.McpServersRead];
        }
        if (path.StartsWith("/api/settings/tools", StringComparison.OrdinalIgnoreCase))
        {
            return [path.Contains("/runtime-config", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/configuration", StringComparison.OrdinalIgnoreCase)
                ? OpenParrotCapabilities.ToolsConfigure
                : write ? OpenParrotCapabilities.ToolsWrite : OpenParrotCapabilities.ToolsRead];
        }
        if (path.StartsWith("/api/settings/tool-signers", StringComparison.OrdinalIgnoreCase))
            return [OpenParrotCapabilities.ToolSignersManage];
        if (path.StartsWith("/api/settings/tool-packages", StringComparison.OrdinalIgnoreCase))
            return [write ? OpenParrotCapabilities.ToolsWrite : OpenParrotCapabilities.ToolsRead];
        if (path.StartsWith("/api/settings/workspace", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.WorkspaceSettingsWrite : OpenParrotCapabilities.WorkspaceSettingsRead];
        }
        if (path.StartsWith("/api/settings/chat-history", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.ChatHistorySettingsWrite : OpenParrotCapabilities.ChatHistorySettingsRead];
        }
        if (path.StartsWith("/api/settings/monitoring", StringComparison.OrdinalIgnoreCase))
        {
            return [write ? OpenParrotCapabilities.MonitoringSettingsWrite : OpenParrotCapabilities.MonitoringSettingsRead];
        }

        return [];
    }

    private static (string? agentId, string? runId, string? workspaceId, string? userId) ResolveResources(Uri? uri)
    {
        var segments = (uri?.AbsolutePath ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? agentId = null;
        string? runId = null;
        string? workspaceId = null;
        // Workspace binds delegated access to both the owner and workspace UUID.
        // Identity grants another user's resource only when the subject is an admin.
        var userId = segments.Length >= 4
            && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            && (segments[1].Equals("workspace", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("settings", StringComparison.OrdinalIgnoreCase))
            && segments[2].Equals("users", StringComparison.OrdinalIgnoreCase)
                ? Uri.UnescapeDataString(segments[3])
                : null;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (segments[index].Equals("agents", StringComparison.OrdinalIgnoreCase))
            {
                agentId = Uri.UnescapeDataString(segments[index + 1]);
            }
            else if (segments[index].Equals("runs", StringComparison.OrdinalIgnoreCase)
                && !segments[index + 1].Equals("by-agent", StringComparison.OrdinalIgnoreCase)
                && !segments[index + 1].Equals("by-job", StringComparison.OrdinalIgnoreCase))
            {
                runId = Uri.UnescapeDataString(segments[index + 1]);
            }
            else if (segments[index].Equals("workspaces", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(Uri.UnescapeDataString(segments[index + 1]), out var parsedWorkspaceId))
            {
                workspaceId = parsedWorkspaceId.ToString("D");
            }
        }
        return (agentId, runId, workspaceId, userId);
    }
}
