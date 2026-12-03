using OpenParrot.Route.Services.Tools;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the <c>GET /api/route/{agentId}/tools</c> route. Resolves the
/// effective toolset for an agent (optionally channel-scoped): the raw
/// allowlist, the pattern-expanded effective allowlist, the configured
/// tools, the channel-policy-filtered tools, the blocked tools, and the
/// risk level required to use the effective set.
/// </summary>
internal sealed class ToolAllowlistEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/{agentId}/tools", (
            HttpContext httpContext,
            string agentId,
            IConfiguration config,
            AgentRuntimeConfigResolver agentRuntimeConfigResolver,
            IToolRegistry toolRegistry,
            IToolPolicyService toolPolicyService,
            ChannelKind? channel) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var agentConfig = agentRuntimeConfigResolver.Resolve(agentId);
            var configuredTools = toolRegistry.ListToolsForAgent(agentId);
            var policyEvaluation = channel is { } requestedChannel
                ? toolPolicyService.EvaluateTools(agentId, requestedChannel, agentConfig, configuredTools)
                : null;
            var diagnostics = toolRegistry.GetAllowlistDiagnostics(agentId);
            var effectiveToolAllowlist = agentRuntimeConfigResolver.ResolveEffectiveToolAllowlist(agentId, toolRegistry.GetRegisteredToolNames());
            var unknownAllowedTools = diagnostics.UnmatchedPatterns
                .Concat(diagnostics.UnknownLiteralNames)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var requiredMinimumRiskLevel = OpenParrot.Shared.Tools.ToolRiskLevel.Max(
                (policyEvaluation?.AllowedTools ?? configuredTools).Select(tool => tool.RiskLevel));

            return Results.Ok(new
            {
                agentId,
                maxToolIterations = agentConfig.MaxToolIterations,
                toolAllowlist = agentConfig.ToolAllowlist,
                allowedToolRiskLevels = agentConfig.AllowedToolRiskLevels,
                requestedChannel = channel,
                tools = policyEvaluation?.AllowedTools ?? configuredTools,
                blockedTools = policyEvaluation?.BlockedTools ?? [],
                unknownAllowedTools,
                effectiveToolAllowlist,
                unmatchedPatterns = diagnostics.UnmatchedPatterns,
                unknownLiteralNames = diagnostics.UnknownLiteralNames,
                requiredMinimumRiskLevel,
                riskLevelSufficient = requiredMinimumRiskLevel is null
                    || OpenParrot.Shared.Tools.ToolRiskLevel.Covers(OpenParrot.Shared.Tools.ToolRiskLevel.Max(agentConfig.AllowedToolRiskLevels), requiredMinimumRiskLevel)
            });
        })
        .WithName("GetAgentTools")
        .WithOpenParrot(m =>
        {
            m.Summary = "Resolve the effective toolset for an agent (optionally channel-scoped)";
            m.Description = "Returns the agent's raw allowlist (which may contain wildcard patterns such as " +
                            "'settings_*' or 'settings_*_read'), the pattern-expanded effective tool allowlist, " +
                            "the configured tools, the channel-policy-filtered tools, the blocked tools, the " +
                            "unmatched patterns and unknown literal allowlist entries, and the risk level the " +
                            "agent must allow in order to use the effective tool set.";
            m.Tags = new List<string> { "route", "tools" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteRead);
        });
    }
}
