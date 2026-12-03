using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

internal sealed class OwnAccountEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapDelete("/api/identity/auth/account", async (
            HttpContext http, UserErasureService erasure, CancellationToken ct) =>
        {
            var caller = OpenParrotPrincipal.From(http);
            if (caller?.Kind != OpenParrotPrincipalKind.User || caller.IsDelegated || string.IsNullOrWhiteSpace(caller.UserId))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var job = await erasure.RequestAsync(caller.UserId, ct, selfService: true);
                return job is null ? Results.NotFound() : Results.Accepted(value: job);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("DeleteOwnAccount")
        .Produces<OpenParrot.Shared.Contracts.UserErasureJobResponse>(StatusCodes.Status202Accepted)
        .RequireScope(OpenParrotSecurity.ScopeIdentitySessionsWrite)
        .WithOpenParrot(m =>
        {
            m.Summary = "Request irreversible deletion of the current user's account";
            m.Description = "Disables the account and revokes all sessions immediately. Cleanup starts after 14 days unless an administrator starts it earlier.";
            m.Tags = ["auth"];
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsWrite);
        });
    }
}
