using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

internal sealed class UserErasureEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/internal/user-erasure", async (
            HttpContext context,
            UserErasureDispatchRequest request,
            UserErasureHandler handler,
            CancellationToken ct) =>
        {
            var principal = OpenParrotPrincipal.From(context);
            if (principal?.Kind != OpenParrotPrincipalKind.Internal
                || !string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.Identity, StringComparison.OrdinalIgnoreCase))
                return Results.Forbid();
            return Results.Ok(await handler.EraseAsync(request, ct));
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("EraseSessionUserData")
        .WithOpenParrot(m =>
        {
            m.Summary = "Erase one bounded batch of user-owned Session data";
            m.Tags = new List<string> { "internal-erasure" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });
    }
}
