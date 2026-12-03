using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the admin session management routes:
/// <list type="bullet">
///   <item><c>GET    /api/identity/users/{userId}/sessions</c></item>
///   <item><c>DELETE /api/identity/users/{userId}/sessions/{sessionId}</c></item>
///   <item><c>DELETE /api/identity/users/{userId}/sessions</c></item>
/// </list>
/// The self-service equivalents under <c>/api/identity/auth/sessions</c>
/// live in <see cref="OwnSessionEndpointModule"/>.
/// </summary>
internal sealed class UserSessionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/users/{userId}/sessions", async (
            string userId,
            bool? includeRevoked,
            TokenService tokens,
            CancellationToken ct) =>
        {
            return Results.Ok(await tokens.ListSessionsAsync(userId, includeRevoked == true, ct));
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityRead)
        .WithName("ListUserSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "List sessions for a user (admin)";
            m.Description = "Admin-only. Returns all sessions for the given user id. Pass `?includeRevoked=true` to include revoked sessions.";
            m.Tags = new List<string> { "users", "sessions" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapDelete("/api/identity/users/{userId}/sessions/{sessionId}", async (
            string userId,
            string sessionId,
            TokenService tokens,
            CancellationToken ct) =>
        {
            return await tokens.RevokeSessionAsync(userId, sessionId, initiatedByAdmin: true, ct)
                ? Results.NoContent()
                : Results.NotFound();
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("RevokeUserSession")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revoke a specific session for a user (admin)";
            m.Description = "Admin-only. Idempotent: returns 404 if the session is unknown.";
            m.Tags = new List<string> { "users", "sessions" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapDelete("/api/identity/users/{userId}/sessions", async (
            string userId,
            TokenService tokens,
            CancellationToken ct) =>
        {
            var revoked = await tokens.RevokeAllSessionsAsync(userId, initiatedByAdmin: true, ct);
            return Results.Ok(new { revoked });
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("RevokeAllUserSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revoke all sessions for a user (admin)";
            m.Description = "Admin-only. Logs the user out of every device. The caller itself is not affected.";
            m.Tags = new List<string> { "users", "sessions" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }
}
