using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class OwnAccountEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapDelete("/api/auth/account", async (HttpContext http, IHttpClientFactory clients,
            IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(http, config, OpenParrotSecurity.ScopeIdentitySessionsWrite);
            if (denied is not null) return denied;
            var caller = OpenParrotPrincipal.From(http);
            if (caller?.Kind != OpenParrotPrincipalKind.User || caller.IsDelegated || string.IsNullOrWhiteSpace(caller.UserId))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await ProxyHelpers.ProxyAsync(http, clients, config, HttpMethod.Delete,
                $"{OpenParrotSecurity.ResolveIdentityBaseUrl(config)}/api/identity/auth/account",
                forwardBody: false, requireInternalKey: false, forwardAuthorization: true, ct: ct);
        })
        .WithName("ProxyDeleteOwnAccount")
        .Produces<OpenParrot.Shared.Contracts.UserErasureJobResponse>(StatusCodes.Status202Accepted)
        .WithOpenParrot(m =>
        {
            m.Summary = "Request deletion of the authenticated account";
            m.Tags = ["auth"];
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentitySessionsWrite);
        });
    }
}
