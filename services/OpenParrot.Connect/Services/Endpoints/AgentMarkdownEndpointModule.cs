using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the per-agent markdown routes
/// (<c>/api/agents/{agentId}/markdown</c>). Read/write access is
/// scoped to users assigned to the agent.
/// </summary>
internal sealed class AgentMarkdownEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents/{agentId}/markdown", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var markdown = await store.GetMarkdownAsync(agentId, cancellationToken);
            return markdown is null ? Results.NotFound() : Results.Ok(markdown);
        })
        .WithName("GetAgentMarkdown")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId markdown";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPut("/api/agents/{agentId}/markdown", async (
            HttpContext httpContext,
            string agentId,
            AgentMarkdownUpsert request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var markdown = await store.UpsertMarkdownAsync(agentId, request, cancellationToken);
            return markdown is null ? Results.NotFound() : Results.Ok(markdown);
        })
        .WithName("UpsertAgentMarkdown")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId markdown";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });
    }
}
