using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class ProjectEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        Describe(routes.MapGet("/api/projects/by-source", (HttpContext ctx, CancellationToken ct) => Forward(ctx, "/by-source?path=" + Uri.EscapeDataString(ctx.Request.Query["path"].ToString()), false, ct)), "PublicProjectsForSource", false);
        foreach (var method in new[] { "GET", "POST" })
            Describe(routes.MapMethods("/api/projects", [method], (HttpContext ctx, CancellationToken ct) => Forward(ctx, "", false, ct)), method + "Projects", method != "GET");
        foreach (var method in new[] { "GET", "PUT" })
            Describe(routes.MapMethods("/api/projects/{id}", [method], (HttpContext ctx, string id, CancellationToken ct) => Forward(ctx, "/" + Id(id), false, ct)), method + "Project", method != "GET");
        foreach (var (suffix, methods) in new[] { ("folder", new[] { "GET" }), ("sources", new[] { "GET", "POST", "DELETE" }), ("sources/assign", new[] { "POST" }), ("search", new[] { "POST" }), ("notes", new[] { "POST" }), ("index", new[] { "GET", "POST" }), ("provision", new[] { "POST" }) })
            foreach (var method in methods)
            {
                var endpoint = routes.MapMethods("/api/projects/{id}/" + suffix, [method], (HttpContext ctx, string id, CancellationToken ct) => Forward(ctx, "/" + Id(id) + "/" + suffix, false, ct));
                if (suffix == "folder") endpoint.Produces<ProjectFolderStatus>();
                if (suffix == "sources/assign") endpoint.Accepts<ProjectSourceAssign>("application/json").Produces<ProjectSourceAssignment>();
                Describe(endpoint, method + "Project" + suffix.Replace("/", ""), method != "GET" && suffix != "search");
            }
        Describe(routes.MapGet("/api/projects/{id}/chats", ListChats), "ListPublicProjectChats", false);
        Describe(routes.MapPut("/api/agents/{agentId}/chat-sessions/{chatId}/project", Assign), "AssignPublicChatProject", true);
        foreach (var method in new[] { "GET", "PUT" })
            Describe(routes.MapMethods("/api/admin/project-embeddings", [method], (HttpContext ctx, CancellationToken ct) => Forward(ctx, "", true, ct)), method + "ProjectEmbeddingConfig", method != "GET", true);
        Describe(routes.MapPost("/api/admin/project-embeddings/test", (HttpContext ctx, CancellationToken ct) => Forward(ctx, "/test", true, ct)), "TestPublicProjectEmbeddings", true, true);
    }
    private static string Id(string id) => Guid.TryParseExact(id, "N", out _) ? id : throw new BadHttpRequestException("Invalid project ID.");
    private static string User(HttpContext ctx) => OpenParrotPrincipal.From(ctx)?.UserId ?? throw new BadHttpRequestException("Authentication required.", 401);
    private static string Settings(IConfiguration c) => (c["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094").TrimEnd('/');
    private static string ProjectUrl(IConfiguration c, string user, string id) => Settings(c) + "/api/settings/users/" + Uri.EscapeDataString(user) + "/projects/" + Id(id);
    private static async Task<IResult> Forward(HttpContext ctx, string suffix, bool admin, CancellationToken ct)
    {
        var user = User(ctx);
        if (admin && OpenParrotPrincipal.From(ctx)?.IsAdmin != true) return Results.Forbid();
        var c = ctx.RequestServices.GetRequiredService<IConfiguration>();
        using var client = ForwardingHelpers.CreateInternalClient(ctx.RequestServices.GetRequiredService<IHttpClientFactory>(), c);
        var target = Settings(c) + (admin ? "/api/settings/project-embeddings" : "/api/settings/users/" + Uri.EscapeDataString(user) + "/projects") + suffix;
        if (ctx.Request.Method == "DELETE") target += "?path=" + Uri.EscapeDataString(ctx.Request.Query["path"].ToString());
        using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            if (ctx.Request.ContentLength > 150000) return Results.BadRequest("Request too large.");
            using var reader = new StreamReader(ctx.Request.Body);
            var buffer = new char[150001];
            var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
            if (length > 150000) return Results.BadRequest("Request too large.");
            var text = new string(buffer, 0, length);
            request.Content = new StringContent(text, System.Text.Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request, ct);
        return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
    }
    private static async Task<IResult> ListChats(HttpContext ctx, string id, IConfiguration c, IHttpClientFactory clients, AgentSettingsGateway agents, CancellationToken ct)
    {
        var user = User(ctx); using var client = ForwardingHelpers.CreateInternalClient(clients, c);
        using var project = await client.GetAsync(ProjectUrl(c, user, id), ct);
        if (!project.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(project, ct);
        using var response = await client.GetAsync(UrlHelpers.ResolveSessionBaseUrl(c) + "/api/projects/" + Id(id) + "/chats?userId=" + Uri.EscapeDataString(user), ct);
        if (!response.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
        var rows = await response.Content.ReadFromJsonAsync<ChatSessionRecord[]>(cancellationToken: ct) ?? [];
        var allowed = new List<ChatSessionRecord>();
        foreach (var row in rows)
            if (await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(ctx, agents, row.AgentId, ct) is null) allowed.Add(row);
        return Results.Ok(allowed);
    }
    private static async Task<IResult> Assign(HttpContext ctx, string agentId, string chatId, ChatProjectWrite body, IConfiguration c, IHttpClientFactory clients, AgentSettingsGateway agents, CancellationToken ct)
    {
        var user = User(ctx);
        var denied = await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(ctx, agents, agentId, ct); if (denied is not null) return denied;
        using var client = ForwardingHelpers.CreateInternalClient(clients, c);
        if (body.ProjectId is not null)
        {
            using var project = await client.GetAsync(ProjectUrl(c, user, body.ProjectId), ct);
            if (!project.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(project, ct);
        }
        var session = UrlHelpers.ResolveSessionBaseUrl(c);
        using var owned = await client.PostAsJsonAsync(session + "/api/agents/" + Uri.EscapeDataString(agentId) + "/chat-sessions/resolve", new ChatSessionResolve(user, ChannelKind.App, chatId), ct);
        if (!owned.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(owned, ct);
        var route = (c["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
        var operation = "project-" + Guid.NewGuid().ToString("N");
        using var gate = await client.PostAsJsonAsync(route + "/api/route/history-compression-gates", new HistoryCompressionGateRequest(agentId, user, ChannelKind.App, operation, chatId), ct);
        if (!gate.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResultAsync<object>(gate, ct);
        using var response = await client.PutAsJsonAsync(session + "/api/agents/" + Uri.EscapeDataString(agentId) + "/chat-sessions/" + Uri.EscapeDataString(chatId) + "/project?userId=" + Uri.EscapeDataString(user), body, ct);
        // Unknown transport outcomes retain the admission gate until reconciled, like chat deletion.
        using var release = await client.DeleteAsync(route + "/api/route/history-compression-gates/" + operation, ct);
        release.EnsureSuccessStatusCode();
        return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
    }
    private static void Describe(RouteHandlerBuilder route, string name, bool write, bool admin = false) => route.WithName(name).WithOpenParrot(m =>
    { m.Summary = name; m.Tags.Add("projects"); m.RequiredScopes.Add(write ? OpenParrotSecurity.ScopeAgentsWrite : OpenParrotSecurity.ScopeAgentsRead); m.AdminOnly = admin; });
}
