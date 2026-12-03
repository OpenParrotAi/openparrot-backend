using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Data;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

internal sealed class UserLifecycleEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/internal/user-lifecycle/{userId}", async (HttpContext http, string userId,
            IdentityDbContext db, IConfiguration config, IHostEnvironment environment, CancellationToken ct) =>
        {
            var caller = OpenParrotPrincipal.From(http);
            if (caller?.Kind != OpenParrotPrincipalKind.Internal
                || (caller.PrincipalName is not (OpenParrotServicePrincipals.Connect or OpenParrotServicePrincipals.Route)
                    && !(caller.PrincipalName == OpenParrotServicePrincipals.LegacyInternal
                        && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(config, environment))))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var user = await db.Users.AsNoTracking().Where(x => x.UserId == userId).Select(x => new { x.Disabled }).SingleOrDefaultAsync(ct);
            var hash = UserErasureFence.Hash(userId);
            // Anonymous external channel subjects may have no account. Tombstones still block deleted IDs.
            var active = user is not null ? !user.Disabled : !await db.Set<UserErasureTombstone>().AnyAsync(x => x.UserIdHash == hash, ct);
            return Results.Ok(new UserLifecycleResponse(active));
        })
        .RequireScope(OpenParrotCapabilities.UserLifecycleRead)
        .WithName("GetInternalUserLifecycle")
        .WithOpenParrot(m => { m.Summary = "Check whether background work may run for a subject";
            m.Internal = true; m.Tags = ["internal", "security"]; m.RequiredScopes.Add(OpenParrotCapabilities.UserLifecycleRead); });
    }
}
