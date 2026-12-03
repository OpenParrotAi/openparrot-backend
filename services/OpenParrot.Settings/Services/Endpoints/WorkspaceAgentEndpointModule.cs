using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the workspace-level settings routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/workspace/agents</c></item>
///   <item><c>PUT /api/settings/workspace/agents</c></item>
/// </list>
/// </summary>
internal sealed class WorkspaceAgentEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/workspace/agents", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.GetWorkspaceAgentSettingsAsync(cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspaceSettingsRead, adminOnly: true)
        .WithName("app.GetWorkspaceAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "List workspace agents";
            m.Tags = new List<string> { "workspace" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceSettingsRead);
        });

        routes.MapPut("/api/settings/workspace/agents", async (
            WorkspaceAgentSettingsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.UpsertWorkspaceAgentSettingsAsync(request, cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspaceSettingsWrite, adminOnly: true)
        .WithName("app.PutWorkspaceAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "List workspace agents";
            m.Tags = new List<string> { "workspace" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspaceSettingsWrite);
        });
    }
}
