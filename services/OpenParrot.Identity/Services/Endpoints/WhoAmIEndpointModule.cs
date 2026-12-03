using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the <c>GET /api/identity/whoami</c> route. Returns the kind,
/// name, user id, role, and effective scopes of the caller as resolved
/// by <see cref="OpenParrotSecurity.Authorize"/>. Used by every service
/// to introspect the bearer / mTLS principal in front of the request.
/// </summary>
internal sealed class WhoAmIEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/whoami", (HttpContext http) =>
        {
            var principal = OpenParrotPrincipal.From(http);
            return Results.Ok(new
            {
                kind = principal?.Kind.ToString(),
                principal = principal?.PrincipalName,
                userId = principal?.UserId,
                role = principal?.Role?.ToString(),
                scopes = principal?.Scopes
            });
        })
        .RequireScope(OpenParrotSecurity.ScopeAgentsRead)
        .WithName("WhoAmI")
        .WithOpenParrot(m =>
        {
            m.Summary = "Inspect the current caller's principal";
            m.Description = "Returns the kind, name, user id, role, and effective scopes of the caller " +
                            "as resolved by `OpenParrotSecurity.Authorize`.";
            m.Tags = new List<string> { "auth" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
}
