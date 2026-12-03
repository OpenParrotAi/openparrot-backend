using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

internal sealed class ChatSessionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string path = "/api/agents/{agentId}/chat-sessions";
        routes.MapGet(path, async (HttpContext context, string agentId, string? userId, int? limit, string? cursor, string? groupKey, string? search, long? revision, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(groupKey is null
                ? await store.ListChatsAsync(agentId, scope.UserId!, Math.Clamp(limit ?? 30, 1, 100), cursor, ct)
                : await store.ListGroupChatsAsync(agentId, scope.UserId!, groupKey, search, Math.Clamp(limit ?? 30, 1, 100), cursor, revision, ct));
        }).Produces<CursorPage<ChatSessionRecord>>().RequireScope(OpenParrotSecurity.ScopeSessionsRead).WithName("ListChatSessions").WithOpenParrot(m => { m.Summary = "List an agent's chats for a user"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });
        routes.MapGet(path + "/{chatSessionId}", async (HttpContext context, string agentId, string chatSessionId, string? userId, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            var chat = await store.GetNavigationChatAsync(agentId, scope.UserId!, chatSessionId, ct);
            context.Response.Headers.CacheControl = "no-store";
            return chat is null ? Results.NotFound() : Results.Ok(chat);
        }).Produces<ChatSessionRecord>().Produces(404).RequireScope(OpenParrotSecurity.ScopeSessionsRead).WithName("GetChatSession")
            .WithOpenParrot(m => { m.Summary = "Get an owned chat without scanning list pages"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });
        routes.MapGet(path + "/{chatSessionId}/activity", async (HttpContext context, string agentId, string chatSessionId, string? userId, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            var activity = await store.GetChatActivityAsync(agentId, scope.UserId!, chatSessionId, ct);
            return activity is null ? Results.NotFound() : Results.Ok(activity);
        }).Produces<ChatActivityStatus>().Produces(404).RequireScope(OpenParrotSecurity.ScopeSessionsRead).WithName("GetChatActivity")
            .WithOpenParrot(m => { m.Summary = "Get the current model or tool activity for an owned chat"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });
        routes.MapGet(path + "/{chatSessionId}/usage", async (HttpContext context, string agentId, string chatSessionId, string? userId, StatisticsService statistics, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            context.Response.Headers.CacheControl = "no-store";
            var usage = await statistics.GetChatUsageAsync(agentId, scope.UserId!, chatSessionId, ct);
            return usage is null ? Results.NotFound() : Results.Ok(usage);
        }).Produces<ChatSessionUsage>().Produces(404).RequireScope(OpenParrotSecurity.ScopeSessionsRead).WithName("GetChatUsage")
            .WithOpenParrot(m => { m.Summary = "Get retained usage for an owned chat, including delegated calls"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });
        routes.MapPost(path, async (HttpContext context, string agentId, string? userId, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            var chat = await store.CreateChatAsync(agentId, scope.UserId!, ct);
            return Results.Created($"/api/agents/{Uri.EscapeDataString(agentId)}/chat-sessions/{chat.ChatSessionId}", chat);
        }).Produces<ChatSessionRecord>(201).RequireScope(OpenParrotSecurity.ScopeSessionsWrite).WithName("CreateChatSession").WithOpenParrot(m => { m.Summary = "Create an empty chat"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite); });
        routes.MapPatch(path + "/{chatSessionId}", async (HttpContext context, string agentId, string chatSessionId, string? userId, ChatSessionRename request, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            return Results.Ok(await store.RenameChatAsync(agentId, scope.UserId!, chatSessionId, request.Title, ct));
        }).Produces<ChatSessionRecord>().RequireScope(OpenParrotSecurity.ScopeSessionsWrite).WithName("RenameChatSession").WithOpenParrot(m => { m.Summary = "Rename a chat"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite); });
        routes.MapDelete(path + "/{chatSessionId}", async (HttpContext context, string agentId, string chatSessionId, string? userId, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            await store.DeleteChatAsync(agentId, scope.UserId!, chatSessionId, ct);
            return Results.NoContent();
        }).Produces(204).Produces(409).RequireScope(OpenParrotSecurity.ScopeSessionsWrite).WithName("DeleteChatSession").WithOpenParrot(m => { m.Summary = "Delete an idle chat after acquiring its Route admission gate"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite); m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Connect); m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal); });
        routes.MapPost(path + "/resolve", async (string agentId, ChatSessionResolve request, SessionStore store, CancellationToken ct) =>
            Results.Ok(new { chatSessionId = await store.ResolveChatIdAsync(agentId, request.UserId, request.Channel, request.ChatSessionId, request.Create, ct) }))
            .RequireScope(OpenParrotSecurity.ScopeSessionsWrite).WithName("ResolveChatSession").WithOpenParrot(m => { m.Summary = "Resolve the default or explicitly selected chat"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite); });
    }
}
