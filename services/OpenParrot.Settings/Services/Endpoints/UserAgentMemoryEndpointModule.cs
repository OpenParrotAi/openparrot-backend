using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-(user, agent) memory document routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/users/{userId}/agents/{agentId}/memory</c></item>
///   <item><c>PUT    /api/settings/users/{userId}/agents/{agentId}/memory</c></item>
///   <item><c>DELETE /api/settings/users/{userId}/agents/{agentId}/memory</c></item>
/// </list>
/// Replaces the legacy agent-level Memory document so memory follows the
/// user-agent assignment.
/// </summary>
internal sealed class UserAgentMemoryEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/users/{userId}/agents/{agentId}/memory", async (
            HttpContext httpContext,
            string userId,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var authorization = await ResolveAuthorizedUserIdAsync(httpContext, store, userId, agentId, cancellationToken);
            if (authorization.userId is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            userId = authorization.userId;
            try
            {
                var document = await store.GetUserAgentMemoryAsync(userId, agentId, cancellationToken);
                return document is null ? Results.NotFound() : Results.Ok(document);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentMemoryRead,
            OpenParrotCapabilities.AgentMemoryRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetUsersBy_userIdAgentsBy_agentIdMemory")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents agentId memory";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentMemoryRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentMemoryRuntimeRead);
        });

        routes.MapPut("/api/settings/users/{userId}/agents/{agentId}/memory", async (
            HttpContext httpContext,
            string userId,
            string agentId,
            AgentMemoryUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var authorization = await ResolveAuthorizedUserIdAsync(httpContext, store, userId, agentId, cancellationToken);
            if (authorization.userId is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            userId = authorization.userId;
            try
            {
                var document = await store.UpsertUserAgentMemoryAsync(userId, agentId, request, cancellationToken);
                return document is null ? Results.NotFound() : Results.Ok(document);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentMemoryWrite,
            OpenParrotCapabilities.AgentMemoryRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.PutUsersBy_userIdAgentsBy_agentIdMemory")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents agentId memory";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentMemoryWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentMemoryRuntimeWrite);
        });

        routes.MapDelete("/api/settings/users/{userId}/agents/{agentId}/memory", async (
            HttpContext httpContext,
            string userId,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var authorization = await ResolveAuthorizedUserIdAsync(httpContext, store, userId, agentId, cancellationToken);
            if (authorization.userId is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            userId = authorization.userId;
            try
            {
                return await store.DeleteUserAgentMemoryAsync(userId, agentId, cancellationToken)
                    ? Results.NoContent()
                    : Results.NotFound();
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentMemoryWrite,
            OpenParrotCapabilities.AgentMemoryRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.DeleteUsersBy_userIdAgentsBy_agentIdMemory")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents agentId memory";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentMemoryWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentMemoryRuntimeWrite);
        });
    }

    private static async Task<(string? userId, bool delegated)> ResolveAuthorizedUserIdAsync(
        HttpContext context,
        SettingsStore store,
        string requestedUserId,
        string agentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User)
        {
            return (requestedUserId, false);
        }
        if (principal.IsAdmin)
        {
            return (requestedUserId, true);
        }
        if (string.IsNullOrWhiteSpace(principal.UserId)
            || await store.GetAgentForUserAsync(principal.UserId, agentId, cancellationToken) is null)
        {
            return (null, true);
        }
        return (principal.UserId, true);
    }
}
