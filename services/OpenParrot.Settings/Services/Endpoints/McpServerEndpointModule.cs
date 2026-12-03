using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the MCP server CRUD routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/mcp-servers</c></item>
///   <item><c>GET    /api/settings/mcp-servers/{serverId}</c></item>
///   <item><c>PUT    /api/settings/mcp-servers/{serverId}</c></item>
///   <item><c>DELETE /api/settings/mcp-servers/{serverId}</c></item>
/// </list>
/// </summary>
internal sealed class McpServerEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/mcp-servers", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.ListMcpServersAsync(cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.McpServersRead, adminOnly: true)
        .WithName("app.GetMcpservers")
        .WithOpenParrot(m =>
        {
            m.Summary = "List mcp-servers";
            m.Tags = new List<string> { "mcp-servers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.McpServersRead);
        });

        routes.MapGet("/api/settings/mcp-servers/{serverId}", async (
            string serverId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var server = await store.GetMcpServerAsync(serverId, cancellationToken);
            return server is null ? Results.NotFound() : Results.Ok(server);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.McpServersRead, adminOnly: true)
        .WithName("app.GetMcpserversBy_serverId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get mcp-servers serverId";
            m.Tags = new List<string> { "mcp-servers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.McpServersRead);
        });

        routes.MapPut("/api/settings/mcp-servers/{serverId}", async (
            string serverId,
            McpServerUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.UpsertMcpServerAsync(serverId, request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.McpServersWrite, adminOnly: true)
        .WithName("app.PutMcpserversBy_serverId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get mcp-servers serverId";
            m.Tags = new List<string> { "mcp-servers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.McpServersWrite);
        });

        routes.MapDelete("/api/settings/mcp-servers/{serverId}", async (
            string serverId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return await store.DeleteMcpServerAsync(serverId, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.McpServersWrite, adminOnly: true)
        .WithName("app.DeleteMcpserversBy_serverId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get mcp-servers serverId";
            m.Tags = new List<string> { "mcp-servers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.McpServersWrite);
        });
    }
}
