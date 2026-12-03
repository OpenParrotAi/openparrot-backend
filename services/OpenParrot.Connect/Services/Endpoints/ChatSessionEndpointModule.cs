using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class ChatSessionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string path = "/api/agents/{agentId}/chat-sessions";
        Describe(routes.MapGet(path, (HttpContext context, string agentId, int? limit, string? cursor, string? groupKey, string? search, long? revision, CancellationToken ct) =>
            ForwardAsync(context, agentId, null, null, limit, cursor, ct, groupKey, search, revision)), "GET");
        routes.MapGet(path + "/{chatSessionId}", (HttpContext context, string agentId, string chatSessionId, CancellationToken ct) =>
            ForwardAsync(context, agentId, chatSessionId, null, null, null, ct)).Produces<ChatSessionRecord>().Produces(404)
            .WithName("GetChatSessionViaConnect").WithOpenParrot(m => { m.Summary = "Get an owned chat"; m.Tags = ["chat-sessions"]; m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead); });
        routes.MapGet(path + "/{chatSessionId}/activity", async (HttpContext context, string agentId, string chatSessionId,
            AgentSettingsGateway agents, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeAgentsRead);
            if (denied is not null) return denied;
            var userId = OpenParrotPrincipal.From(context)?.UserId;
            if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
            denied = await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(context, agents, agentId, ct);
            if (denied is not null) return denied;
            context.Response.Headers.CacheControl = "no-store";
            return await ForwardingHelpers.ForwardSessionGetAsync<ChatActivityStatus>(clients, config,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/agents/{Uri.EscapeDataString(agentId)}/chat-sessions/{Uri.EscapeDataString(chatSessionId)}/activity?userId={Uri.EscapeDataString(userId)}", ct);
        }).Produces<ChatActivityStatus>().Produces(404).WithName("GetChatActivityViaConnect").WithOpenParrot(m =>
        {
            m.Summary = "Get the current activity for an owned chat";
            m.Tags = ["chat-sessions"];
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
        routes.MapGet(path + "/{chatSessionId}/usage", async (HttpContext context, string agentId, string chatSessionId,
            AgentSettingsGateway agents, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeAgentsRead);
            if (denied is not null) return denied;
            var userId = OpenParrotPrincipal.From(context)?.UserId;
            if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
            denied = await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(context, agents, agentId, ct);
            if (denied is not null) return denied;
            context.Response.Headers.CacheControl = "no-store";
            return await ForwardingHelpers.ForwardSessionGetAsync<ChatSessionUsage>(clients, config,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/agents/{Uri.EscapeDataString(agentId)}/chat-sessions/{Uri.EscapeDataString(chatSessionId)}/usage?userId={Uri.EscapeDataString(userId)}", ct);
        }).Produces<ChatSessionUsage>().Produces(404).WithName("GetChatUsageViaConnect").WithOpenParrot(m =>
        {
            m.Summary = "Get retained token and estimated cost totals for an owned chat";
            m.Tags = ["chat-sessions"];
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
        Describe(routes.MapPost(path, (HttpContext context, string agentId, CancellationToken ct) =>
            ForwardAsync(context, agentId, null, null, null, null, ct)), "POST");
        Describe(routes.MapPatch(path + "/{chatSessionId}", (HttpContext context, string agentId, string chatSessionId, ChatSessionRename request, CancellationToken ct) =>
            ForwardAsync(context, agentId, chatSessionId, request, null, null, ct)), "PATCH");
        Describe(routes.MapDelete(path + "/{chatSessionId}", (HttpContext context, string agentId, string chatSessionId, CancellationToken ct) =>
            ForwardAsync(context, agentId, chatSessionId, null, null, null, ct)), "DELETE");
    }

    private static void Describe(RouteHandlerBuilder route, string method)
    {
        if (method == "GET") route.Produces<CursorPage<ChatSessionRecord>>();
        if (method == "POST") route.Produces<ChatSessionRecord>(201);
        if (method == "PATCH") route.Produces<ChatSessionRecord>();
        if (method == "DELETE") route.Produces(204).Produces(409);
        route.WithName(method + "ChatSessionsViaConnect").WithOpenParrot(m =>
        {
            m.Summary = method + " chat sessions";
            m.Tags = ["chat-sessions"];
            m.RequiredScopes.Add(method == "GET" ? OpenParrotSecurity.ScopeAgentsRead : OpenParrotSecurity.ScopeAgentsWrite);
        });
    }

    private static async Task<IResult> ForwardAsync(HttpContext context, string agentId, string? id, ChatSessionRename? rename, int? limit, string? cursor, CancellationToken ct, string? groupKey = null, string? search = null, long? revision = null)
    {
        var method = context.Request.Method;
        if (method == "GET") context.Response.Headers.CacheControl = "no-store";
        var agents = context.RequestServices.GetRequiredService<AgentSettingsGateway>();
        var clients = context.RequestServices.GetRequiredService<IHttpClientFactory>();
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        var scope = method == "GET" ? OpenParrotSecurity.ScopeAgentsRead : OpenParrotSecurity.ScopeAgentsWrite;
        var error = OpenParrotSecurity.Authorize(context, config, scope);
        if (error is not null) return error;
        var userId = OpenParrotPrincipal.From(context)?.UserId;
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        error = await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(context, agents, agentId, ct);
        if (error is not null) return error;
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        var baseUrl = UrlHelpers.ResolveSessionBaseUrl(config);
        var target = $"{baseUrl}/api/agents/{Uri.EscapeDataString(agentId)}/chat-sessions" + (id is null ? "" : $"/{Uri.EscapeDataString(id)}") + $"?userId={Uri.EscapeDataString(userId)}";
        if (method == "GET") target += $"&limit={Uri.EscapeDataString((limit?.ToString() ?? ""))}&cursor={Uri.EscapeDataString((cursor ?? ""))}";
        if (method == "GET" && groupKey is not null)
        {
            target += $"&groupKey={Uri.EscapeDataString(groupKey)}&search={Uri.EscapeDataString(search ?? "")}";
            if (revision is not null) target += $"&revision={revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        if (method == "PATCH")
        {
            if (rename is null || string.IsNullOrWhiteSpace(rename.Title) || rename.Title.Trim().Length > 120) return Results.BadRequest("The title must contain 1–120 characters.");
            request.Content = JsonContent.Create(rename);
        }
        var gate = "delete-" + Guid.NewGuid().ToString("N");
        var routeBase = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
        if (method == "DELETE")
        {
            // Check ownership before acquiring a gate, including for valid IDs owned by another user.
            using var resolved = await client.PostAsJsonAsync($"{baseUrl}/api/agents/{Uri.EscapeDataString(agentId)}/chat-sessions/resolve", new ChatSessionResolve(userId, ChannelKind.App, id), ct);
            if (!resolved.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(resolved, ct);
            using var locked = await client.PostAsJsonAsync($"{routeBase}/api/route/history-compression-gates", new HistoryCompressionGateRequest(agentId, userId, ChannelKind.App, gate, id), ct);
            if (!locked.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(locked, ct);
        }
        using var response = await client.SendAsync(request, ct);
        if (method == "GET" && response.IsSuccessStatusCode && id is not null)
        {
            var chat = await response.Content.ReadFromJsonAsync<ChatSessionRecord>(ct);
            if (chat is null) return Results.NotFound();
            using var activity = await client.PostAsJsonAsync($"{routeBase}/api/route/chat-activity", new ChatSessionActivityRequest(userId, [chat.ChatSessionId]), ct);
            if (!activity.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(activity, ct);
            var active = await activity.Content.ReadFromJsonAsync<string[]>(ct) ?? [];
            return Results.Ok(chat with { IsWorking = chat.IsWorking || active.Contains(chat.ChatSessionId) });
        }
        if (method == "GET" && response.IsSuccessStatusCode)
        {
            var page = await response.Content.ReadFromJsonAsync<CursorPage<ChatSessionRecord>>(ct);
            using var activityResponse = await client.PostAsJsonAsync($"{routeBase}/api/route/chat-activity", new ChatSessionActivityRequest(userId, page?.Items.Select(chat => chat.ChatSessionId).ToArray() ?? []), ct);
            if (!activityResponse.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(activityResponse, ct);
            var active = await activityResponse.Content.ReadFromJsonAsync<string[]>(ct) ?? [];
            if (page is not null) return Results.Ok(new CursorPage<ChatSessionRecord>(page.Items.Select(chat => chat with { IsWorking = chat.IsWorking || active.Contains(chat.ChatSessionId) }).ToArray(), page.NextCursor));
        }
        if (method == "DELETE" && !response.IsSuccessStatusCode)
        {
            // Unknown transport outcomes retain the gate: deletion may already have committed.
            using var release = await client.DeleteAsync($"{routeBase}/api/route/history-compression-gates/{gate}", ct);
            release.EnsureSuccessStatusCode();
        }
        return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
    }
}
