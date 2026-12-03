using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the <c>GET /api/settings/agents/{agentId}/runtime</c> route —
/// the runtime view of a single agent.
/// </summary>
internal sealed class AgentRuntimeEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/agents/{agentId}/runtime", async (
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var runtime = await store.GetRuntimeAsync(agentId, cancellationToken);
            return runtime is null ? Results.NotFound() : Results.Ok(runtime);
        })
        .Produces<AgentRuntimeSettingsDocument>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentsRead,
            OpenParrotCapabilities.AgentRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetAgentsBy_agentIdRuntime")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId runtime";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentRuntimeRead);
        });
    }
}
