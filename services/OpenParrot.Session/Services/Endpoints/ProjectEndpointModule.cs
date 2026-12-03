using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

internal sealed class ProjectEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        Map(routes.MapGet("/api/projects/chats/{chatId}", async (HttpContext ctx, string chatId, string userId, SessionStore s, CancellationToken ct) =>
        { var scope = SessionPrincipalHelpers.ResolveScopedUserId(ctx, userId); return scope.ErrorResult ?? Results.Ok(await s.GetProjectChatAsync(scope.UserId!, chatId, ct)); }), "GetProjectChat");
        Map(routes.MapGet("/api/projects/{id}/chats", async (HttpContext ctx, string id, string userId, SessionStore s, CancellationToken ct) =>
        { var scope = SessionPrincipalHelpers.ResolveScopedUserId(ctx, userId); return scope.ErrorResult ?? Results.Ok(await s.ProjectChatsAsync(scope.UserId!, id, ct)); }), "ListProjectChats");
        Map(routes.MapPut("/api/agents/{agentId}/chat-sessions/{chatId}/project", async (HttpContext ctx, string agentId, string chatId, string userId, ChatProjectWrite body, SessionStore s, CancellationToken ct) =>
        { var scope = SessionPrincipalHelpers.ResolveScopedUserId(ctx, userId); return scope.ErrorResult ?? Results.Ok(await s.AssignProjectAsync(scope.UserId!, agentId, chatId, body.ProjectId, ct)); }), "AssignChatProject", true);
    }
    private static void Map(RouteHandlerBuilder route, string name, bool write = false) => route.WithName(name).WithOpenParrot(m =>
    {
        m.Summary = name; m.Internal = true;
        m.RequiredScopes.Add(write ? OpenParrotSecurity.ScopeSessionsWrite : OpenParrotSecurity.ScopeSessionsRead);
        m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Connect);
        if (!write) m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Route);
        m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal);
    }).AddEndpointFilter(async (context, next) =>
    {
        var httpContext = context.HttpContext;
        if (string.Equals(OpenParrotPrincipal.From(httpContext)?.PrincipalName,
                OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
            && !OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                httpContext.RequestServices.GetRequiredService<IConfiguration>(),
                httpContext.RequestServices.GetService<IHostEnvironment>()))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        return await next(context);
    });
}
