using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed record EnsurePersonalVaultRequest(string WorkspaceId);

internal sealed class PersonalVaultProvisioningEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPut("/api/internal/users/{userId}/personal-vault", async (
            HttpContext context,
            string userId,
            EnsurePersonalVaultRequest request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(context);
            if (principal?.Kind != OpenParrotPrincipalKind.Internal
                || !string.Equals(
                    principal.PrincipalName,
                    OpenParrotServicePrincipals.Identity,
                    StringComparison.OrdinalIgnoreCase))
            {
                return Results.Forbid();
            }

            try
            {
                return Results.Ok(await store.EnsurePersonalVaultAsync(
                    userId,
                    request.WorkspaceId,
                    cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .Produces<UserWorkspaceProfile>()
        .RequireScope(OpenParrotSecurity.ScopeSettingsWrite)
        .WithName("EnsurePersonalVault")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Ensure a newly created user has a personal vault";
            metadata.Description = "Identity-only idempotent publication of a staged personal-vault workspace.";
            metadata.Tags = ["internal", "users", "workspaces"];
            metadata.Internal = true;
            metadata.AllowedInternalServices.Add(OpenParrotServicePrincipals.Identity);
            metadata.RequiredScopes.Add(OpenParrotSecurity.ScopeSettingsWrite);
        });
    }
}
