using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

internal sealed class AccessTokenStateEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/identity/internal/access-token-introspection", async (
            HttpContext http,
            AccessTokenIntrospectionRequest request,
            IAccessTokenStateService state,
            IConfiguration configuration,
            IHostEnvironment hostEnvironment,
            CancellationToken ct) =>
        {
            var caller = OpenParrotPrincipal.From(http);
            var legacyDevelopmentCaller = caller?.Kind == OpenParrotPrincipalKind.Internal
                && string.Equals(caller.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase)
                && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                    configuration,
                    hostEnvironment);
            if (caller?.Kind != OpenParrotPrincipalKind.Internal
                || (!string.Equals(caller.PrincipalName, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                    && !legacyDevelopmentCaller))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            return Results.Ok(await state.IntrospectAsync(request, ct));
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityRead)
        .WithName("IntrospectAccessTokenState")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Confirm current access-token account state";
            metadata.Description = "Connect-only, fail-closed live account/security-version and JTI revocation check.";
            metadata.Tags = ["internal", "security"];
            metadata.Internal = true;
            metadata.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPost("/api/identity/users/{userId}/access-token-revocations", async (
            string userId,
            AccessTokenRevocationRequest request,
            IAccessTokenStateService state,
            CancellationToken ct) =>
            await state.RevokeAsync(userId, request.AccessToken, ct)
                ? Results.NoContent()
                : Results.BadRequest())
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("RevokeUserAccessToken")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Emergency-revoke one access token";
            metadata.Description = "Validates the supplied token, records its JTI until expiry, and leaves the user's other access tokens active.";
            metadata.Tags = ["users", "sessions", "security"];
            metadata.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }
}
