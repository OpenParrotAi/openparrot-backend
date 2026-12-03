using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the user-assignment routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/users/{userId}/agents</c></item>
///   <item><c>PUT /api/settings/users/{userId}/agents</c></item>
/// </list>
/// </summary>
internal sealed class UserAgentAssignmentEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/users/{userId}/agents", async (
            HttpContext httpContext,
            string userId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                userId = principal.UserId ?? string.Empty;
            }
            try
            {
                return Results.Ok(await store.GetUserAgentAssignmentsAsync(userId, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.AgentAssignmentsRead,
            adminOnly: false,
            OpenParrotServicePrincipals.Workspace)
        .WithName("app.GetUsersBy_userIdAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentAssignmentsRead);
        });

        routes.MapPut("/api/settings/users/{userId}/agents", async (
            string userId,
            UserAgentAssignmentsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.ReplaceUserAgentAssignmentsAsync(userId, request.AgentIds, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentAssignmentsWrite, adminOnly: true)
        .WithName("app.PutUsersBy_userIdAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId agents";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentAssignmentsWrite);
        });
    }
}
