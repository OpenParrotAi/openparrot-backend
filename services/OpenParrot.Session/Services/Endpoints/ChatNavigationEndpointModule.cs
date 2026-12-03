using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

internal sealed class ChatNavigationEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string path = "/api/agents/{agentId}/chat-navigation";
        Describe(routes.MapGet(path, async (HttpContext context, string agentId, string? userId, string? search, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await store.GetChatNavigationAsync(agentId, scope.UserId!, search, ct));
        }).Produces<ChatNavigationGroup[]>(), "GetChatNavigation", false);
        Describe(routes.MapPatch(path + "/groups/{groupKey}", async (HttpContext context, string agentId, string groupKey, string? userId,
            ChatNavigationGroupUpdate request, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            return Results.Ok(await store.UpdateChatNavigationAsync(agentId, scope.UserId!, groupKey, request, ct));
        }).Produces<ChatNavigationGroup>().Produces(409), "UpdateChatNavigation", true);
        Describe(routes.MapPost(path + "/groups/{groupKey}/move", async (HttpContext context, string agentId, string groupKey, string? userId,
            ChatNavigationMove request, SessionStore store, CancellationToken ct) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(context, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            return Results.Ok(await store.MoveNavigationChatAsync(agentId, scope.UserId!, groupKey, request, ct));
        }).Produces<ChatNavigationGroup>().Produces(409), "MoveNavigationChat", true);
    }

    private static void Describe(RouteHandlerBuilder route, string name, bool write)
    {
        var scope = write ? OpenParrotSecurity.ScopeSessionsWrite : OpenParrotSecurity.ScopeSessionsRead;
        route.RequireScope(scope).WithName(name).WithOpenParrot(m =>
        {
            m.Summary = name;
            m.Internal = true;
            m.RequiredScopes.Add(scope);
        });
    }
}
