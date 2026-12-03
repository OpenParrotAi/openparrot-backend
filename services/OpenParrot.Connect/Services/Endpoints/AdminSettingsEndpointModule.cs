using System.Net;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>Admin-only typed facades for Settings resources consumed by the control plane.</summary>
internal sealed class AdminSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        var admin = routes.MapGroup("/api/admin/settings");

        admin.MapGet("/mcp-servers/{serverId}/tools", async (HttpContext context, string serverId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersRead);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ListMcpToolsAsync(serverId, ct)));
        }).WithName("AdminListMcpTools").WithOpenParrot(Describe("List MCP tools", OpenParrotCapabilities.McpServersRead));

        admin.MapPost("/mcp-servers/{serverId}/discover", async (HttpContext context, string serverId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersWrite);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.DiscoverMcpToolsAsync(serverId, ct)));
        }).WithName("AdminDiscoverMcpTools").WithOpenParrot(Describe("Discover MCP tools", OpenParrotCapabilities.McpServersWrite));

        admin.MapPut("/mcp-servers/{serverId}/tools/approval", async (HttpContext context, string serverId, McpToolApproval request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersWrite);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ApproveMcpToolAsync(serverId, request, ct)));
        }).WithName("AdminApproveMcpTool").WithOpenParrot(Describe("Approve an MCP tool revision", OpenParrotCapabilities.McpServersWrite));

        admin.MapGet("/workspace/agents", async (HttpContext context, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.WorkspaceSettingsRead);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.GetWorkspaceAgentSettingsAsync(ct)));
        }).WithName("AdminGetWorkspaceAgentSettings").WithOpenParrot(Describe("Get workspace agent settings", OpenParrotCapabilities.WorkspaceSettingsRead));

        admin.MapPut("/workspace/agents", async (HttpContext context, WorkspaceAgentSettingsUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.WorkspaceSettingsWrite);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.UpsertWorkspaceAgentSettingsAsync(request, ct)));
        }).WithName("AdminPutWorkspaceAgentSettings").WithOpenParrot(Describe("Update workspace agent settings", OpenParrotCapabilities.WorkspaceSettingsWrite));

        admin.MapGet("/search", async (HttpContext context, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.SearchSettingsRead);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.GetWebSearchSettingsAsync(ct)));
        }).WithName("AdminGetWebSearchSettings").WithOpenParrot(Describe("Get web search settings", OpenParrotCapabilities.SearchSettingsRead));

        admin.MapPut("/search", async (HttpContext context, WebSearchSettingsUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.SearchSettingsWrite);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.UpsertWebSearchSettingsAsync(request, ct)));
        }).WithName("AdminPutWebSearchSettings").WithOpenParrot(Describe("Update web search settings", OpenParrotCapabilities.SearchSettingsWrite));

        admin.MapGet("/mcp-servers", async (HttpContext context, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersRead);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ListMcpServersAsync(ct)));
        }).WithName("AdminListMcpServers").WithOpenParrot(Describe("List MCP servers", OpenParrotCapabilities.McpServersRead));

        admin.MapGet("/mcp-servers/{serverId}", async (HttpContext context, string serverId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersRead);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var server = await gateway.GetMcpServerAsync(serverId, ct);
                return server is null ? Results.NotFound() : Results.Ok(server);
            });
        }).WithName("AdminGetMcpServer").WithOpenParrot(Describe("Get an MCP server", OpenParrotCapabilities.McpServersRead));

        admin.MapPut("/mcp-servers/{serverId}", async (HttpContext context, string serverId, McpServerUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersWrite);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.UpsertMcpServerAsync(serverId, request, ct)));
        }).WithName("AdminPutMcpServer").WithOpenParrot(Describe("Create or update an MCP server", OpenParrotCapabilities.McpServersWrite));

        admin.MapDelete("/mcp-servers/{serverId}", async (HttpContext context, string serverId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.McpServersWrite);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () => await gateway.DeleteMcpServerAsync(serverId, ct) ? Results.NoContent() : Results.NotFound());
        }).WithName("AdminDeleteMcpServer").WithOpenParrot(Describe("Delete an MCP server", OpenParrotCapabilities.McpServersWrite));

        admin.MapGet("/tools", async (HttpContext context, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.ToolsRead);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ListToolsAsync(ct)));
        }).WithName("AdminListTools").WithOpenParrot(Describe("List tools", OpenParrotCapabilities.ToolsRead));

        admin.MapGet("/tools/{name}", async (HttpContext context, string name, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.ToolsRead);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var tool = await gateway.GetToolAsync(name, ct);
                return tool is null ? Results.NotFound() : Results.Ok(tool);
            });
        }).WithName("AdminGetTool").WithOpenParrot(Describe("Get a tool", OpenParrotCapabilities.ToolsRead));

        if (NativeExternalTools.IsAvailable)
        {
            admin.MapPost("/tools", async (HttpContext context, ToolCreate request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            {
                var denied = Authorize(context, config, OpenParrotCapabilities.ToolsWrite);
                if (denied is not null) return denied;
                return await ExecuteAsync(async () =>
                {
                    var tool = await gateway.CreateToolAsync(request, ct);
                    return Results.Created($"/api/admin/settings/tools/{Uri.EscapeDataString(tool.Name)}", tool);
                });
            }).WithName("AdminCreateTool").WithOpenParrot(Describe("Create a tool", OpenParrotCapabilities.ToolsWrite));

            admin.MapPut("/tools/{name}", async (HttpContext context, string name, ToolUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            {
                var denied = Authorize(context, config, OpenParrotCapabilities.ToolsWrite);
                return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.UpsertToolAsync(name, request, ct)));
            }).WithName("AdminPutTool").WithOpenParrot(Describe("Update a tool", OpenParrotCapabilities.ToolsWrite));

            admin.MapDelete("/tools/{name}", async (HttpContext context, string name, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            {
                var denied = Authorize(context, config, OpenParrotCapabilities.ToolsWrite);
                if (denied is not null) return denied;
                return await ExecuteAsync(async () => await gateway.DeleteToolAsync(name, ct) ? Results.NoContent() : Results.NotFound());
            }).WithName("AdminDeleteTool").WithOpenParrot(Describe("Delete a tool", OpenParrotCapabilities.ToolsWrite));

            admin.MapGet("/tools/{name}/runtime-config", async (HttpContext context, string name, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            {
                var denied = Authorize(context, config, OpenParrotCapabilities.ToolsConfigure);
                if (denied is not null) return denied;
                return await ExecuteAsync(async () =>
                {
                    var runtime = await gateway.GetToolRuntimeConfigAsync(name, ct);
                    return runtime is null ? Results.NotFound() : Results.Ok(runtime);
                });
            }).WithName("AdminGetToolRuntimeConfig").WithOpenParrot(Describe("Get tool runtime configuration", OpenParrotCapabilities.ToolsConfigure));

            admin.MapPut("/tools/{name}/runtime-config", async (HttpContext context, string name, ExternalToolRuntimeConfigUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
            {
                var denied = Authorize(context, config, OpenParrotCapabilities.ToolsConfigure);
                return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.UpsertToolRuntimeConfigAsync(name, request, ct)));
            }).WithName("AdminPutToolRuntimeConfig").WithOpenParrot(Describe("Update tool runtime configuration", OpenParrotCapabilities.ToolsConfigure));

        }

        admin.MapGet("/channels/email/{accountId}/polling", async (HttpContext context, string accountId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsRead);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var polling = await gateway.GetEmailAccountPollingAsync(accountId, ct);
                return polling is null ? Results.NotFound() : Results.Ok(polling);
            });
        }).WithName("AdminGetEmailPolling").WithOpenParrot(Describe("Get email polling settings", OpenParrotCapabilities.EmailSettingsRead));

        admin.MapPut("/channels/email/{accountId}/polling", async (HttpContext context, string accountId, EmailAccountPollingUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var polling = await gateway.UpsertEmailAccountPollingAsync(accountId, request, ct);
                return polling is null ? Results.NotFound() : Results.Ok(polling);
            });
        }).WithName("AdminPutEmailPolling").WithOpenParrot(Describe("Update email polling settings", OpenParrotCapabilities.EmailSettingsWrite));

        admin.MapGet("/channels/email/{accountId}/rules", async (HttpContext context, string accountId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsRead);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ListEmailRoutingRulesAsync(accountId, ct)));
        }).WithName("AdminListEmailRules").WithOpenParrot(Describe("List email routing rules", OpenParrotCapabilities.EmailSettingsRead));

        admin.MapPost("/channels/email/{accountId}/rules", async (HttpContext context, string accountId, EmailRoutingRuleUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var rule = await gateway.CreateEmailRoutingRuleAsync(accountId, request, ct);
                return rule is null
                    ? Results.NotFound()
                    : Results.Created($"/api/admin/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules/{Uri.EscapeDataString(rule.RuleId)}", rule);
            });
        }).WithName("AdminCreateEmailRule").WithOpenParrot(Describe("Create an email routing rule", OpenParrotCapabilities.EmailSettingsWrite));

        admin.MapGet("/channels/email/{accountId}/rules/{ruleId}", async (HttpContext context, string accountId, string ruleId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsRead);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var rule = await gateway.GetEmailRoutingRuleAsync(accountId, ruleId, ct);
                return rule is null ? Results.NotFound() : Results.Ok(rule);
            });
        }).WithName("AdminGetEmailRule").WithOpenParrot(Describe("Get an email routing rule", OpenParrotCapabilities.EmailSettingsRead));

        admin.MapPut("/channels/email/{accountId}/rules/{ruleId}", async (HttpContext context, string accountId, string ruleId, EmailRoutingRuleUpsert request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var rule = await gateway.UpsertEmailRoutingRuleAsync(accountId, ruleId, request, ct);
                return rule is null ? Results.NotFound() : Results.Ok(rule);
            });
        }).WithName("AdminPutEmailRule").WithOpenParrot(Describe("Update an email routing rule", OpenParrotCapabilities.EmailSettingsWrite));

        admin.MapDelete("/channels/email/{accountId}/rules/{ruleId}", async (HttpContext context, string accountId, string ruleId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () => await gateway.DeleteEmailRoutingRuleAsync(accountId, ruleId, ct) ? Results.NoContent() : Results.NotFound());
        }).WithName("AdminDeleteEmailRule").WithOpenParrot(Describe("Delete an email routing rule", OpenParrotCapabilities.EmailSettingsWrite));

        admin.MapPost("/channels/email/{accountId}/rules/reorder", async (HttpContext context, string accountId, EmailRoutingRuleReorder request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () => await gateway.ReorderEmailRoutingRulesAsync(accountId, request, ct) ? Results.NoContent() : Results.NotFound());
        }).WithName("AdminReorderEmailRules").WithOpenParrot(Describe("Reorder email routing rules", OpenParrotCapabilities.EmailSettingsWrite));

        admin.MapGet("/agents/{agentId}/runtime", async (HttpContext context, string agentId, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = Authorize(context, config, OpenParrotCapabilities.AgentsRead);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var runtime = await gateway.GetAgentRuntimeSettingsAsync(agentId, ct);
                return runtime is null ? Results.NotFound() : Results.Ok(runtime);
            });
        }).WithName("AdminGetAgentRuntimeSettings").WithOpenParrot(Describe("Get agent runtime settings", OpenParrotCapabilities.AgentsRead));
    }

    private static IResult? Authorize(HttpContext context, IConfiguration config, string capability)
        => AdminAuthorizationHelpers.Authorize(context, config, capability);

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (AgentConfigurationValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (AgentSettingsAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static Action<OpenParrotOperationMetadata> Describe(string summary, string capability) => operation =>
    {
        operation.Summary = summary;
        operation.Tags = ["admin", "settings"];
        operation.RequiredScopes.Add(capability);
    };
}
