using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class ChatNavigationEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string path = "/api/agents/{agentId}/chat-navigation";
        Describe(routes.MapGet(path, (HttpContext context, string agentId, string? search, CancellationToken ct) =>
            ForwardAsync(context, agentId, null, search, null, ct)).Produces<ChatNavigationGroup[]>(), "GetChatNavigationViaConnect", false);
        Describe(routes.MapPatch(path + "/groups/{groupKey}", (HttpContext context, string agentId, string groupKey,
            ChatNavigationGroupUpdate request, CancellationToken ct) => ForwardAsync(context, agentId, groupKey, null, request, ct))
            .Produces<ChatNavigationGroup>().Produces(409), "UpdateChatNavigationViaConnect", true);
        Describe(routes.MapPost(path + "/groups/{groupKey}/move", (HttpContext context, string agentId, string groupKey,
            ChatNavigationMove request, CancellationToken ct) => ForwardAsync(context, agentId, groupKey, null, request, ct))
            .Produces<ChatNavigationGroup>().Produces(409), "MoveNavigationChatViaConnect", true);
    }

    private static void Describe(RouteHandlerBuilder route, string name, bool write) => route.WithName(name).WithOpenParrot(m =>
    {
        m.Summary = name;
        m.Tags = ["chat-sessions"];
        m.RequiredScopes.Add(write ? OpenParrotSecurity.ScopeAgentsWrite : OpenParrotSecurity.ScopeAgentsRead);
    });

    private static async Task<IResult> ForwardAsync(HttpContext context, string agentId, string? groupKey, string? search, object? body, CancellationToken ct)
    {
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        var scope = context.Request.Method == "GET" ? OpenParrotSecurity.ScopeAgentsRead : OpenParrotSecurity.ScopeAgentsWrite;
        var denied = OpenParrotSecurity.Authorize(context, config, scope);
        if (denied is not null) return denied;
        var userId = OpenParrotPrincipal.From(context)?.UserId;
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        denied = await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(context,
            context.RequestServices.GetRequiredService<AgentSettingsGateway>(), agentId, ct);
        if (denied is not null) return denied;
        if (groupKey is not null && groupKey != "unassigned" && !Guid.TryParseExact(groupKey, "N", out _))
            return Results.BadRequest("Invalid chat group.");
        if (search?.Length > 120) return Results.BadRequest("Search must not exceed 120 characters.");
        var target = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/agents/{Uri.EscapeDataString(agentId)}/chat-navigation";
        if (groupKey is not null) target += $"/groups/{Uri.EscapeDataString(groupKey)}" + (body is ChatNavigationMove ? "/move" : "");
        target += $"?userId={Uri.EscapeDataString(userId)}";
        if (search is not null) target += $"&search={Uri.EscapeDataString(search)}";
        var client = ForwardingHelpers.CreateInternalClient(context.RequestServices.GetRequiredService<IHttpClientFactory>(), config);
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, ct);
        context.Response.Headers.CacheControl = "no-store";
        return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
    }
}
