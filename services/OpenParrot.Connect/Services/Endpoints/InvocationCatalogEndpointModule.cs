using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>Returns the skills and workflows an authenticated user may explicitly invoke through an agent.</summary>
internal sealed class InvocationCatalogEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/invocations/catalog", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway gateway,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var auth = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (auth is not null) return auth;
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId)) return Results.StatusCode(403);

            var userId = principal.UserId;
            var agentAccess = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, gateway, agentId, cancellationToken, forbiddenWhenUnassigned: true);
            if (agentAccess is not null) return agentAccess;
            var agent = await gateway.GetAsync(agentId, cancellationToken);
            if (agent is null) return Results.NotFound();

            var skills = await gateway.ListSkillsForUserAsync(userId, principal.IsAdmin, cancellationToken);
            var eligibleSkills = skills.Where(skill =>
                skill.SkillType == SkillType.UserSkill
                && (string.Equals(skill.OwnerUserId, userId, StringComparison.Ordinal)
                    || skill.AgentAllowance == SkillAgentAllowance.AlwaysAllowed
                    || (agent.SkillAllowlist ?? []).Contains(skill.Name, StringComparer.OrdinalIgnoreCase)))
                .ToArray();

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            var response = await client.GetAsync(
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates?ownerUserId={Uri.EscapeDataString(userId)}&visible=true",
                cancellationToken);
            if (!response.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResponseAsync(response, cancellationToken);
            var workflows = await response.Content.ReadFromJsonAsync<IReadOnlyList<DelegationPlanTemplateDocument>>(ForwardingHelpers.CreateSessionJsonOptions(), cancellationToken) ?? [];
            var eligibleWorkflows = workflows.Where(workflow =>
                DelegationPlanTemplateValidator.GetNodeTargetValidationError(agentId, workflow.Nodes, agent.DelegationAllowlist ?? []) is null)
                .ToArray();
            return Results.Ok(new InvocationCatalog(eligibleSkills, eligibleWorkflows));
        })
        .WithName("GetInvocationCatalog")
        .WithOpenParrot(m =>
        {
            m.Summary = "List skills and workflows invokable through an agent";
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
}
