using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Security;

public static class OpenParrotSecurity
{
    public const string ApiKeyHeader = "X-OpenParrot-ApiKey";
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string InternalClientName = "OpenParrot.Internal";
    public const int MinimumApiKeyLength = 32;

    private const string ClientApiKeyEnabledSetting = "OpenParrot:Security:ClientApiKeyEnabled";
    private const string ClientApiKeySetting = "OpenParrot:Security:ClientApiKey";
    private const string ClientUserIdSetting = "OpenParrot:Security:ClientUserId";
    private const string ClientAllowedAgentIdsSetting = "OpenParrot:Security:ClientAllowedAgentIds";
    private const string LegacyInternalApiKeyEnabledSetting = "OpenParrot:Security:AllowLegacyInternalApiKey";
    private const string InternalApiKeySetting = "OpenParrot:Security:InternalApiKey";

    private static readonly HashSet<string> ReviewedClientScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        ScopeMessagesWrite,
        ScopeTelegramInbound,
        ScopeQuestionsWrite,
        OpenParrotCapabilities.RunsRead
    };

    private static readonly HashSet<string> KnownDevelopmentApiKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dev-client-key",
        "dev-internal-key",
        "test-client-key",
        "test-internal-key",
        "legacy-fallback-key",
        "replace-with-random-client-api-key",
        "replace-with-random-internal-api-key",
        "__GENERATE__"
    };

    public const string ScopeMessagesWrite = "messages:write";
    public const string ScopeTelegramInbound = "telegram:inbound";
    public const string ScopeTelegramOutbound = "telegram:outbound";
    public const string ScopeEmailInbound = "email:inbound";
    public const string ScopeEmailOutbound = "email:outbound";
    public const string ScopeRouteWrite = "route:write";
    public const string ScopeRouteRead = "route:read";
    public const string ScopeSessionsWrite = "sessions:write";
    public const string ScopeSessionsRead = "sessions:read";
    public const string ScopeAuditWrite = "audit:write";
    public const string ScopeAgentsRead = "agents:read";
    public const string ScopeAgentsWrite = "agents:write";
    public const string ScopeSettingsRead = "settings:read";
    public const string ScopeSettingsWrite = "settings:write";
    public const string ScopeIdentityRead = "identity:read";
    public const string ScopeIdentityWrite = "identity:write";
    public const string ScopeIdentitySessionsRead = "identity:sessions:read";
    public const string ScopeIdentitySessionsWrite = "identity:sessions:write";
    public const string ScopeTasksRead = "tasks:read";
    public const string ScopeTasksWrite = "tasks:write";
    public const string ScopeQuestionsWrite = "questions:write";
    public const string ScopeMonitoringWrite = "monitoring:write";

    private static readonly string[] UserRoleScopes =
    [
        ScopeMessagesWrite,
        ScopeAgentsRead,
        ScopeAgentsWrite,
        ScopeIdentitySessionsRead,
        ScopeIdentitySessionsWrite,
        ScopeSessionsRead,
        ScopeTasksRead,
        ScopeTasksWrite,
        ScopeQuestionsWrite,
        OpenParrotCapabilities.VaultRead,
        OpenParrotCapabilities.VaultWrite,
        OpenParrotCapabilities.UserProfileRead,
        OpenParrotCapabilities.UserProfileWrite,
        OpenParrotCapabilities.WorkspacesRead,
        OpenParrotCapabilities.WorkspacesWrite,
        OpenParrotCapabilities.AgentAssignmentsRead,
        OpenParrotCapabilities.AgentMemoryRead,
        OpenParrotCapabilities.AgentMemoryWrite,
        OpenParrotCapabilities.SkillsRead,
        OpenParrotCapabilities.SkillsWrite,
        OpenParrotCapabilities.JobsRead,
        OpenParrotCapabilities.JobsWrite,
        OpenParrotCapabilities.EmailSettingsRead,
        OpenParrotCapabilities.EmailSettingsWrite,
        OpenParrotCapabilities.DeletionImpactRead,
        OpenParrotCapabilities.WorkflowsRead,
        OpenParrotCapabilities.WorkflowsWrite,
        OpenParrotCapabilities.WorkflowsRun,
        OpenParrotCapabilities.WorkflowsShare,
        OpenParrotCapabilities.RunsRead
    ];

    private static readonly string[] AdminRoleScopes =
    [
        ScopeMessagesWrite,
        ScopeAgentsRead,
        ScopeAgentsWrite,
        ScopeSessionsRead,
        ScopeSessionsWrite,
        ScopeTasksRead,
        ScopeTasksWrite,
        ScopeRouteRead,
        ScopeRouteWrite,
        ScopeIdentityRead,
        ScopeIdentityWrite,
        ScopeIdentitySessionsRead,
        ScopeIdentitySessionsWrite,
        ScopeQuestionsWrite,
        OpenParrotCapabilities.VaultRead,
        OpenParrotCapabilities.VaultWrite,
        OpenParrotCapabilities.UserProfileRead,
        OpenParrotCapabilities.UserProfileWrite,
        OpenParrotCapabilities.WorkspacesRead,
        OpenParrotCapabilities.WorkspacesWrite,
        OpenParrotCapabilities.AgentAssignmentsRead,
        OpenParrotCapabilities.AgentAssignmentsWrite,
        OpenParrotCapabilities.AgentMemoryRead,
        OpenParrotCapabilities.AgentMemoryWrite,
        OpenParrotCapabilities.SkillsRead,
        OpenParrotCapabilities.SkillsWrite,
        OpenParrotCapabilities.JobsRead,
        OpenParrotCapabilities.JobsWrite,
        OpenParrotCapabilities.EmailSettingsRead,
        OpenParrotCapabilities.EmailSettingsWrite,
        OpenParrotCapabilities.TelegramSettingsRead,
        OpenParrotCapabilities.TelegramSettingsWrite,
        OpenParrotCapabilities.ProviderSettingsRead,
        OpenParrotCapabilities.ProviderSettingsWrite,
        OpenParrotCapabilities.ProviderSettingsRefresh,
        OpenParrotCapabilities.SearchSettingsRead,
        OpenParrotCapabilities.SearchSettingsWrite,
        OpenParrotCapabilities.ToolsRead,
        OpenParrotCapabilities.McpServersRead,
        OpenParrotCapabilities.McpServersWrite,
        OpenParrotCapabilities.WorkspaceSettingsRead,
        OpenParrotCapabilities.WorkspaceSettingsWrite,
        OpenParrotCapabilities.ChatHistorySettingsRead,
        OpenParrotCapabilities.ChatHistorySettingsWrite,
        OpenParrotCapabilities.MonitoringSettingsRead,
        OpenParrotCapabilities.MonitoringSettingsWrite,
        OpenParrotCapabilities.DeletionImpactRead,
        OpenParrotCapabilities.WorkflowsRead,
        OpenParrotCapabilities.WorkflowsWrite,
        OpenParrotCapabilities.WorkflowsRun,
        OpenParrotCapabilities.WorkflowsShare,
        OpenParrotCapabilities.RunsRead,
        OpenParrotCapabilities.RouteAdmin
    ];

    public static bool ClientApiKeyEnabled(IConfiguration config) =>
        ReadEnabledFlag(config, ClientApiKeyEnabledSetting);

    public static string ClientApiKey(IConfiguration config) =>
        config[ClientApiKeySetting] ?? string.Empty;

    public static string InternalApiKey(IConfiguration config) =>
        config[InternalApiKeySetting] ?? string.Empty;

    public static string? ClientUserId(IConfiguration config)
    {
        var configured = config[ClientUserIdSetting];
        return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
    }

    public static IReadOnlyList<string> ClientAllowedAgentIds(IConfiguration config) =>
        SplitConfiguredValues(config[ClientAllowedAgentIdsSetting]);

    public static string ClientScopes(IConfiguration config) =>
        config["OpenParrot:Security:ClientScopes"]
        ?? string.Join(',', ScopeMessagesWrite, ScopeTelegramInbound, ScopeQuestionsWrite, OpenParrotCapabilities.RunsRead);

    public static string InternalScopes(IConfiguration config) =>
        config["OpenParrot:Security:InternalScopes"]
        ?? string.Join(',', ScopeRouteWrite, ScopeRouteRead, ScopeSessionsWrite, ScopeSessionsRead, ScopeAuditWrite, ScopeTelegramOutbound, ScopeEmailInbound, ScopeEmailOutbound, ScopeAgentsRead, ScopeAgentsWrite, ScopeSettingsRead, ScopeSettingsWrite, ScopeIdentityRead, ScopeIdentityWrite, ScopeTasksRead, ScopeTasksWrite, ScopeQuestionsWrite, ScopeMonitoringWrite, OpenParrotCapabilities.UserLifecycleRead);

    public static bool AllowLegacyInternalApiKey(IConfiguration config, IHostEnvironment? hostEnvironment = null)
    {
        _ = hostEnvironment;
        return ReadEnabledFlag(config, LegacyInternalApiKeyEnabledSetting);
    }

    /// <summary>
    /// Returns whether the legacy internal API key may bridge a local-source
    /// staging call. This exception is deliberately narrower than general
    /// legacy-key compatibility: it is unavailable outside Development and
    /// whenever the internal mTLS mesh is enabled.
    /// </summary>
    public static bool AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
        IConfiguration config,
        IHostEnvironment? hostEnvironment)
        => hostEnvironment?.IsDevelopment() == true
            && !OpenParrotInternalMeshTls.Enabled(config)
            && AllowLegacyInternalApiKey(config, hostEnvironment);

    /// <summary>
    /// Validates opt-in static API-key authentication before a service starts.
    /// Disabled modes do not require a credential; enabled modes always fail
    /// closed when their credential or resource binding is incomplete.
    /// </summary>
    public static void ValidateApiKeyConfiguration(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        ValidateEnabledFlag(config, ClientApiKeyEnabledSetting);
        ValidateEnabledFlag(config, LegacyInternalApiKeyEnabledSetting);

        if (ClientApiKeyEnabled(config))
        {
            ValidateApiKey(ClientApiKey(config), ClientApiKeySetting);

            if (ClientUserId(config) is null)
            {
                throw new InvalidOperationException(
                    $"{ClientUserIdSetting} must identify the integration subject when client API-key authentication is enabled.");
            }

            var allowedAgentIds = ClientAllowedAgentIds(config);
            if (allowedAgentIds.Count == 0 || allowedAgentIds.Any(value => value == "*"))
            {
                throw new InvalidOperationException(
                    $"{ClientAllowedAgentIdsSetting} must contain one or more explicit agent IDs when client API-key authentication is enabled; wildcards are not allowed.");
            }

            var configuredScopes = SplitConfiguredValues(ClientScopes(config))
                .Select(NormalizeScope)
                .ToArray();
            if (configuredScopes.Length == 0
                || configuredScopes.Any(scope => scope == "*" || !ReviewedClientScopes.Contains(scope)))
            {
                throw new InvalidOperationException(
                    "OpenParrot:Security:ClientScopes may contain only the reviewed Client integration scopes: "
                    + string.Join(',', ReviewedClientScopes.Order(StringComparer.Ordinal)) + ".");
            }
        }

        if (AllowLegacyInternalApiKey(config))
        {
            ValidateApiKey(InternalApiKey(config), InternalApiKeySetting);
        }
    }

    public static bool ClientCanActForUser(OpenParrotPrincipal? principal, string? userId) =>
        principal?.Kind == OpenParrotPrincipalKind.Client
        && !string.IsNullOrWhiteSpace(principal.UserId)
        && string.Equals(principal.UserId, userId?.Trim(), StringComparison.Ordinal);

    public static bool ClientCanAccessAgent(OpenParrotPrincipal? principal, string? agentId) =>
        principal?.Kind == OpenParrotPrincipalKind.Client
        && !string.IsNullOrWhiteSpace(agentId)
        && principal.Resources.Contains($"agent:{agentId.Trim()}", StringComparer.Ordinal);

    public static string ResolveIdentityBaseUrl(IConfiguration config) =>
        (config["OpenParrot:IdentityBaseUrl"] ?? "http://localhost:5095").TrimEnd('/');

    public static string? NormalizeIdempotencyKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        return normalized.Length <= 128 && normalized.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or ':' or '.')
            ? normalized
            : null;
    }

    public static string BuildInternalTokenEndpoint(IConfiguration config) =>
        $"{ResolveIdentityBaseUrl(config)}/api/identity/internal/token";

    public static string BuildInternalTokenExchangeEndpoint(IConfiguration config) =>
        $"{ResolveIdentityBaseUrl(config)}/api/identity/internal/token-exchange";

    public static IResult? Authorize(HttpContext httpContext, IConfiguration config, string requiredScope)
    {
        if (httpContext.Request.Headers.TryGetValue(ApiKeyHeader, out var headerValues))
        {
            var providedKey = headerValues.ToString();
            if (string.IsNullOrWhiteSpace(providedKey))
            {
                return Results.Unauthorized();
            }

            string scopes;
            string principalName;
            OpenParrotPrincipalKind kind;
            string? userId = null;
            UserRole? role = null;
            IReadOnlyList<string>? resources = null;

            if (ClientApiKeyEnabled(config) && ApiKeysMatch(providedKey, ClientApiKey(config)))
            {
                userId = ClientUserId(config);
                var allowedAgentIds = ClientAllowedAgentIds(config);
                if (userId is null || allowedAgentIds.Count == 0)
                {
                    return Results.Unauthorized();
                }

                scopes = ClientScopes(config);
                principalName = $"integration:{userId}";
                kind = OpenParrotPrincipalKind.Client;
                role = UserRole.User;
                resources =
                [
                    $"user:{userId}",
                    .. allowedAgentIds.Select(agentId => $"agent:{agentId}")
                ];
            }
            else if (AllowLegacyInternalApiKey(config, httpContext.RequestServices?.GetService<IHostEnvironment>())
                && ApiKeysMatch(providedKey, InternalApiKey(config)))
            {
                scopes = InternalScopes(config);
                principalName = "internal";
                kind = OpenParrotPrincipalKind.Internal;
            }
            else
            {
                return Results.Unauthorized();
            }

            if (kind == OpenParrotPrincipalKind.Internal)
            {
                var mtlsResult = ValidateInternalMeshCertificate(httpContext, config, expectedPrincipalName: null);
                if (mtlsResult is not null)
                {
                    return mtlsResult;
                }
            }

            return FinalizeAuthorization(httpContext, config, requiredScope, scopes, principalName, kind, userId, role, null, null, null, resources);
        }

        var authHeader = httpContext.Request.Headers.Authorization.ToString();
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            return AuthorizeJwtToken(httpContext, config, requiredScope, token);
        }

        return Results.Unauthorized();
    }

    /// <summary>
    /// Authorizes a client-facing downstream operation. User authority must
    /// arrive as a Connect-delegated actor token; direct user/admin JWTs and
    /// bare services are rejected unless the service is explicitly allowed.
    /// </summary>
    public static IResult? AuthorizeGatewayCapability(
        HttpContext httpContext,
        IConfiguration config,
        string requiredCapability,
        bool adminOnly = false,
        params string[] allowedInternalServices)
    {
        var authResult = Authorize(httpContext, config, requiredCapability);
        if (authResult is not null)
        {
            return authResult;
        }

        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User)
        {
            return principal.IsDelegated
                && string.Equals(principal.AuthorizedParty, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                && (!adminOnly || principal.IsAdmin)
                    ? null
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (principal?.Kind != OpenParrotPrincipalKind.Internal)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var legacyDevelopmentCaller = string.Equals(principal.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase)
            && AllowLegacyInternalApiKey(config, httpContext.RequestServices?.GetService<IHostEnvironment>());
        return legacyDevelopmentCaller
            || allowedInternalServices.Contains(principal.PrincipalName, StringComparer.OrdinalIgnoreCase)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    private static IResult? AuthorizeJwtToken(HttpContext httpContext, IConfiguration config, string requiredScope, string token)
    {
        var logger = httpContext.RequestServices is null
            ? null
            : httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("OpenParrot.Security");
        try
        {
            OpenParrotJwt.ValidateVerificationConfiguration(config);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "JWT authorization failed for {Method} {Path}: verification keys are not configured.", httpContext.Request.Method, httpContext.Request.Path);
            return Results.Unauthorized();
        }

        var tokenKind = ReadPrincipalKind(token);
        var currentService = ResolveCurrentServicePrincipal(httpContext, config);
        if (string.IsNullOrWhiteSpace(currentService))
        {
            return Results.Unauthorized();
        }
        ClaimsPrincipal? jwtPrincipal;
        if (tokenKind == OpenParrotPrincipalKind.Delegated)
        {
            if (!OpenParrotJwt.TryValidateDelegated(token, config, currentService, out jwtPrincipal)
                || jwtPrincipal is null)
            {
                logger?.LogWarning("Delegated JWT authorization failed for {Method} {Path}: token audience or signature validation failed.", httpContext.Request.Method, httpContext.Request.Path);
                return Results.Unauthorized();
            }

            var authorizedParty = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimAuthorizedParty)?.Value;
            var targetAudience = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimTargetAudience)?.Value;
            var certificateBinding = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimCertificateBinding)?.Value;
            if (string.IsNullOrWhiteSpace(authorizedParty)
                || !string.Equals(targetAudience, currentService, StringComparison.OrdinalIgnoreCase)
                || ValidateInternalMeshCertificate(httpContext, config, authorizedParty) is not null
                || (OpenParrotInternalMeshTls.Enabled(config)
                    && !OpenParrotInternalMeshTls.MatchesClientCertificateBinding(httpContext, certificateBinding)))
            {
                logger?.LogWarning("Delegated JWT authorization failed for {Method} {Path}: caller, audience, or certificate binding mismatch.", httpContext.Request.Method, httpContext.Request.Path);
                return Results.Unauthorized();
            }

            var delegatedUserId = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimUserId)?.Value;
            var delegatedRoleClaim = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimRole)?.Value;
            var delegatedScopes = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimScopes)?.Value ?? string.Empty;
            if (string.IsNullOrWhiteSpace(delegatedUserId)
                || !Enum.TryParse<UserRole>(delegatedRoleClaim, true, out var delegatedRole))
            {
                return Results.Unauthorized();
            }

            return FinalizeAuthorization(
                httpContext,
                config,
                requiredScope,
                delegatedScopes,
                authorizedParty,
                OpenParrotPrincipalKind.User,
                delegatedUserId,
                delegatedRole,
                jwtPrincipal,
                authorizedParty,
                targetAudience,
                jwtPrincipal.FindAll(OpenParrotJwt.ClaimResource).Select(claim => claim.Value).ToArray());
        }

        if (tokenKind == OpenParrotPrincipalKind.Internal)
        {
            if (!OpenParrotJwt.TryValidateService(token, config, currentService, out jwtPrincipal) || jwtPrincipal is null)
            {
                logger?.LogWarning("Service JWT authorization failed for {Method} {Path}: token validation failed.", httpContext.Request.Method, httpContext.Request.Path);
                return Results.Unauthorized();
            }
        }
        else if (string.Equals(currentService, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase))
        {
            if (!OpenParrotJwt.TryValidateUser(token, config, out jwtPrincipal) || jwtPrincipal is null)
            {
                logger?.LogWarning("User JWT authorization failed for {Method} {Path}: token validation failed.", httpContext.Request.Method, httpContext.Request.Path);
                return Results.Unauthorized();
            }
        }
        else
        {
            logger?.LogWarning("JWT authorization failed for {Method} {Path}: user tokens are accepted only by Connect.", httpContext.Request.Method, httpContext.Request.Path);
            return Results.Unauthorized();
        }

        var resolvedPrincipal = OpenParrotPrincipal.From(jwtPrincipal);
        if (resolvedPrincipal?.Kind == OpenParrotPrincipalKind.Internal)
        {
            var mtlsResult = ValidateInternalMeshCertificate(httpContext, config, resolvedPrincipal.PrincipalName);
            if (mtlsResult is not null)
            {
                return mtlsResult;
            }

            return FinalizeAuthorization(
                httpContext,
                config,
                requiredScope,
                resolvedPrincipal.Scopes,
                resolvedPrincipal.PrincipalName,
                OpenParrotPrincipalKind.Internal,
                null,
                null,
                jwtPrincipal,
                null,
                null,
                null);
        }

        var userId = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimUserId)?.Value;
        var roleClaim = jwtPrincipal.FindFirst(OpenParrotJwt.ClaimRole)?.Value;
        if (string.IsNullOrEmpty(userId) || !Enum.TryParse<UserRole>(roleClaim, true, out var role))
        {
            logger?.LogWarning("JWT authorization failed for {Method} {Path}: user token claims are incomplete.", httpContext.Request.Method, httpContext.Request.Path);
            return Results.Unauthorized();
        }

        var scopeArray = role == UserRole.Admin ? AdminRoleScopes : UserRoleScopes;
        return FinalizeAuthorization(
            httpContext,
            config,
            requiredScope,
            string.Join(',', scopeArray),
            $"user:{userId}",
            OpenParrotPrincipalKind.User,
            userId,
            role,
            jwtPrincipal,
            null,
            null,
            null);
    }

    private static IResult? FinalizeAuthorization(
        HttpContext httpContext,
        IConfiguration config,
        string requiredScope,
        string scopes,
        string principalName,
        OpenParrotPrincipalKind kind,
        string? userId,
        UserRole? role,
        ClaimsPrincipal? existingPrincipal,
        string? authorizedParty,
        string? targetAudience,
        IReadOnlyList<string>? resources)
    {
        var normalizedRequiredScope = NormalizeScope(requiredScope);
        var scopeList = scopes
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeScope)
            .ToArray();

        var hasRequiredScope = scopeList.Contains(normalizedRequiredScope, StringComparer.OrdinalIgnoreCase);
        if (!hasRequiredScope
            && kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principalName, "internal", StringComparison.OrdinalIgnoreCase)
            && AllowLegacyInternalApiKey(config, httpContext.RequestServices?.GetService<IHostEnvironment>()))
        {
            // Explicit legacy compatibility for migration fixtures. Named
            // service JWTs never receive this wildcard behavior.
            var writeCapability = normalizedRequiredScope.EndsWith(":write", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.EndsWith(":manage", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.EndsWith(":configure", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.EndsWith(":advance", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.EndsWith(":run", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.EndsWith(":share", StringComparison.OrdinalIgnoreCase);
            var routeCapability = normalizedRequiredScope.StartsWith("workflows:", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.StartsWith("runs:", StringComparison.OrdinalIgnoreCase)
                || normalizedRequiredScope.StartsWith("route-admin:", StringComparison.OrdinalIgnoreCase);
            var legacyScope = routeCapability
                ? (writeCapability ? ScopeRouteWrite : ScopeRouteRead)
                : (writeCapability ? ScopeSettingsWrite : ScopeSettingsRead);
            hasRequiredScope = scopeList.Contains(legacyScope, StringComparer.OrdinalIgnoreCase);
        }

        if (!hasRequiredScope)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var claims = new List<Claim>
        {
            new("principal", principalName),
            new("scopes", scopes),
            new("openparrot:principalKind", kind.ToString())
        };
        if (!string.IsNullOrEmpty(userId))
        {
            claims.Add(new Claim(OpenParrotJwt.ClaimUserId, userId));
        }
        if (role is not null)
        {
            claims.Add(new Claim(OpenParrotJwt.ClaimRole, role.Value.ToString()));
        }
        if (existingPrincipal is not null)
        {
            foreach (var c in existingPrincipal.Claims)
            {
                if (claims.All(existing => existing.Type != c.Type))
                {
                    claims.Add(c);
                }
            }
        }

        var identity = new ClaimsIdentity(claims, existingPrincipal is null ? "ApiKey" : "Bearer");
        httpContext.User = new ClaimsPrincipal(identity);
        httpContext.Items[OpenParrotPrincipal.ItemKey] = new OpenParrotPrincipal(
            kind,
            principalName,
            scopes,
            userId,
            role,
            authorizedParty,
            targetAudience,
            resources);
        return null;
    }

    private static IResult? ValidateInternalMeshCertificate(HttpContext httpContext, IConfiguration config, string? expectedPrincipalName)
    {
        if (OpenParrotInternalMeshTls.ValidateCallerCertificate(httpContext, config, expectedPrincipalName, out var error))
        {
            return null;
        }

        var logger = httpContext.RequestServices is null
            ? null
            : httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("OpenParrot.Security");
        logger?.LogWarning(
            "Internal mesh certificate validation failed for {Method} {Path}. Expected principal: {ExpectedPrincipal}. Reason: {Reason}",
            httpContext.Request.Method,
            httpContext.Request.Path,
            expectedPrincipalName ?? "<none>",
            error ?? "<unknown>");

        return Results.Unauthorized();
    }

    private static string NormalizeScope(string scope) => scope.Trim().Replace('.', ':');

    private static bool ReadEnabledFlag(IConfiguration config, string settingName) =>
        bool.TryParse(config[settingName], out var enabled) && enabled;

    private static void ValidateEnabledFlag(IConfiguration config, string settingName)
    {
        var configured = config[settingName];
        if (!string.IsNullOrWhiteSpace(configured) && !bool.TryParse(configured, out _))
        {
            throw new InvalidOperationException($"{settingName} must be either true or false.");
        }
    }

    private static void ValidateApiKey(string apiKey, string settingName)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"{settingName} must be configured when its API-key authentication mode is enabled.");
        }

        if (KnownDevelopmentApiKeys.Contains(apiKey.Trim()))
        {
            throw new InvalidOperationException($"{settingName} contains a known development or placeholder credential.");
        }

        if (apiKey.Length < MinimumApiKeyLength)
        {
            throw new InvalidOperationException($"{settingName} must contain at least {MinimumApiKeyLength} characters.");
        }

        if (apiKey.Distinct().Take(8).Count() < 8)
        {
            throw new InvalidOperationException($"{settingName} does not contain enough distinct characters for an API-key credential.");
        }
    }

    private static bool ApiKeysMatch(string providedKey, string configuredKey)
    {
        if (string.IsNullOrWhiteSpace(providedKey)
            || string.IsNullOrWhiteSpace(configuredKey)
            || configuredKey.Length < MinimumApiKeyLength
            || KnownDevelopmentApiKeys.Contains(configuredKey.Trim())
            || configuredKey.Distinct().Take(8).Count() < 8)
        {
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(providedKey);
        var configuredBytes = Encoding.UTF8.GetBytes(configuredKey);
        return providedBytes.Length == configuredBytes.Length
            && CryptographicOperations.FixedTimeEquals(providedBytes, configuredBytes);
    }

    private static IReadOnlyList<string> SplitConfiguredValues(string? configured) =>
        string.IsNullOrWhiteSpace(configured)
            ? []
            : configured
                .Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

    private static OpenParrotPrincipalKind? ReadPrincipalKind(string token)
    {
        try
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
            var value = jwt.Claims.FirstOrDefault(claim => claim.Type == OpenParrotJwt.ClaimPrincipalKind)?.Value;
            return Enum.TryParse<OpenParrotPrincipalKind>(value, true, out var parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveCurrentServicePrincipal(HttpContext httpContext, IConfiguration config)
    {
        var configured = config["OpenParrot:Security:InternalMesh:ServiceName"]
            ?? config["OpenParrot:ServiceName"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().ToLowerInvariant();
        }

        var environment = httpContext.RequestServices?.GetService<IHostEnvironment>();
        var applicationName = environment?.ApplicationName ?? string.Empty;
        const string prefix = "OpenParrot.";
        if (applicationName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = applicationName[prefix.Length..].ToLowerInvariant();
            return OpenParrotServicePrincipals.All.Contains(candidate, StringComparer.OrdinalIgnoreCase)
                ? candidate
                : null;
        }

        return null;
    }
}
