using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Settings.Services.Helpers;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class McpToolEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/mcp-servers/{serverId}/tools", async (string serverId, SettingsStore store, CancellationToken ct) =>
            await Execute(async () => Results.Ok(await store.GetMcpToolsAsync(serverId, ct))))
            .RequireSettingsCapability(OpenParrotCapabilities.McpServersRead, adminOnly: true)
            .WithName("ListMcpTools").WithOpenParrot(m => { m.Summary = "List discovered MCP tools"; m.RequiredScopes.Add(OpenParrotCapabilities.McpServersRead); });

        routes.MapPost("/api/settings/mcp-servers/{serverId}/discover", async (string serverId, SettingsStore store,
            [Microsoft.AspNetCore.Mvc.FromServices] IHttpClientFactory clients, IConfiguration config, CancellationToken ct) => await Execute(async () =>
        {
            var server = await store.GetMcpServerAsync(serverId, ct);
            if (server is null) return Results.NotFound();
            var baseUrl = config["OpenParrot:EgressBaseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl)) throw new SettingsValidationException("The outbound broker is not configured.");
            using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
            using var response = await client.PostAsJsonAsync($"{baseUrl.TrimEnd('/')}/api/egress/mcp/discover", new McpDiscoverRequest(serverId), ct);
            if (!response.IsSuccessStatusCode) throw new SettingsValidationException("MCP tool discovery is unavailable.");
            var result = await response.Content.ReadFromJsonAsync<McpDiscoverResponse>(McpJson.Options, ct);
            if (result is null || result.Failure is not null)
                throw new SettingsValidationException(result?.Failure?.Message ?? "MCP discovery returned an empty response.");
            return Results.Ok(await store.SaveMcpDiscoveryAsync(serverId, server.UpdatedAt, result.Tools, ct));
        }))
            .RequireSettingsCapability(OpenParrotCapabilities.McpServersWrite, adminOnly: true)
            .WithName("DiscoverMcpTools").WithOpenParrot(m => { m.Summary = "Discover MCP tools without granting execution"; m.RequiredScopes.Add(OpenParrotCapabilities.McpServersWrite); });

        routes.MapPut("/api/settings/mcp-servers/{serverId}/tools/approval", async (string serverId, McpToolApproval request, SettingsStore store, CancellationToken ct) =>
            await Execute(async () => Results.Ok(await store.ApproveMcpToolAsync(serverId, request, ct))))
            .RequireSettingsCapability(OpenParrotCapabilities.McpServersWrite, adminOnly: true)
            .WithName("ApproveMcpTool").WithOpenParrot(m => { m.Summary = "Approve or revoke an MCP tool revision"; m.RequiredScopes.Add(OpenParrotCapabilities.McpServersWrite); });

        routes.MapGet("/api/settings/runtime/mcp-servers/{serverId}/connection", async (HttpContext context, string serverId, SettingsStore store, CancellationToken ct) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(context)) return Results.StatusCode(403);
            var connection = await store.GetMcpRuntimeConnectionAsync(serverId, ct);
            return connection is null ? Results.NotFound() : Results.Ok(connection);
        }).RequireSettingsCapability(OpenParrotCapabilities.McpRuntimeUse, allowedInternalServices: [OpenParrotServicePrincipals.Egress])
            .WithName("GetMcpRuntimeConnection").WithOpenParrot(m => { m.Summary = "Read current MCP execution policy"; m.RequiredScopes.Add(OpenParrotCapabilities.McpRuntimeUse); m.Internal = true; });
    }

    private static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (SettingsValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        { return Results.BadRequest(new { error = "MCP discovery is unavailable." }); }
    }
}
