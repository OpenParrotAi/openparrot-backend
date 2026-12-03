using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the bearer-authenticated self-service session routes:
/// <list type="bullet">
///   <item><c>GET    /api/identity/auth/sessions</c> — list</item>
///   <item><c>DELETE /api/identity/auth/sessions/{sessionId}</c> — revoke one</item>
///   <item><c>DELETE /api/identity/auth/sessions</c> — revoke all</item>
/// </list>
/// All three require a User-kind principal (Bearer JWT). The
/// admin-scoped equivalents under <c>/api/identity/users/{userId}/sessions</c>
/// live in <see cref="UserSessionEndpointModule"/>.
/// </summary>
internal sealed class OwnSessionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/auth/sessions", async (
            HttpContext http,
            TokenService tokens,
            bool? includeRevoked,
            CancellationToken ct) =>
        {
            var principal = OpenParrotPrincipal.From(http);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await tokens.ListSessionsAsync(principal.UserId, includeRevoked == true, ct));
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentitySessionsRead)
        .WithName("ListOwnSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "List the current user's active sessions";
            m.Description = "Returns the sessions belonging to the calling user. Pass `?includeRevoked=true` to also see revoked sessions.";
            m.Tags = new List<string> { "auth", "sessions" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsRead);
        });

        routes.MapDelete("/api/identity/auth/sessions/{sessionId}", async (
            HttpContext http,
            string sessionId,
            TokenService tokens,
            CancellationToken ct) =>
        {
            var principal = OpenParrotPrincipal.From(http);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await tokens.RevokeSessionAsync(principal.UserId, sessionId, initiatedByAdmin: false, ct)
                ? Results.NoContent()
                : Results.NotFound();
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentitySessionsWrite)
        .WithName("RevokeOwnSession")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revoke one of the current user's sessions";
            m.Description = "Revokes a specific session belonging to the caller. Idempotent: returns 404 if the session is unknown.";
            m.Tags = new List<string> { "auth", "sessions" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsWrite);
        });

        routes.MapDelete("/api/identity/auth/sessions", async (
            HttpContext http,
            TokenService tokens,
            CancellationToken ct) =>
        {
            var principal = OpenParrotPrincipal.From(http);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var revoked = await tokens.RevokeAllSessionsAsync(principal.UserId, initiatedByAdmin: false, ct);
            return Results.Ok(new { revoked });
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentitySessionsWrite)
        .WithName("RevokeAllOwnSessions")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revoke all of the current user's sessions";
            m.Description = "Logs the caller out of every device. The current request's session is also revoked.";
            m.Tags = new List<string> { "auth", "sessions" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsWrite);
        });
    }
}
