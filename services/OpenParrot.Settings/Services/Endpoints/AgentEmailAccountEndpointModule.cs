using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the <c>GET /api/settings/agents/{agentId}/channels/email/accounts</c>
/// route — the per-agent view of which email accounts the agent is wired to.
/// </summary>
internal sealed class AgentEmailAccountEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/agents/{agentId}/channels/email/accounts", async (
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.ListAgentEmailAccountsAsync(agentId, cancellationToken));
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.EmailSettingsRead,
            OpenParrotCapabilities.EmailRuntimeSend,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetAgentsBy_agentIdChannelsEmailAccounts")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels email accounts";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailRuntimeSend);
        });
    }
}
