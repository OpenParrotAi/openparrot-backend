using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the internal-mTLS-only <c>POST /api/identity/internal/token</c>
/// route. Service-to-service token issuer: the caller must present a
/// validated mTLS client certificate. The certificate is the sole source of
/// the service identity.
/// </summary>
internal sealed class InternalServiceTokenEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/identity/internal/token", (
            HttpContext http,
            InternalServiceTokenRequest request,
            IConfiguration config,
            JwtTokenIssuer jwtIssuer,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("OpenParrot.Identity.InternalToken");

            if (!OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(http, config, out var serviceName, out var error)
                || string.IsNullOrWhiteSpace(serviceName))
            {
                logger.LogWarning("Internal token request rejected: {Error}", error ?? "unknown caller principal resolution failure");
                return Results.Json(new { error = error ?? "Internal service caller could not be resolved." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var audience = request.Audience?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(audience)
                || !OpenParrotServicePrincipals.All.Contains(audience, StringComparer.OrdinalIgnoreCase))
            {
                const string audienceError = "Internal token requests must name one known destination audience.";
                logger.LogWarning("Internal token request rejected for principal {Principal}: {Error}", serviceName, audienceError);
                return Results.Json(new { error = audienceError }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (!OpenParrotServicePrincipals.All.Contains(serviceName, StringComparer.OrdinalIgnoreCase))
            {
                logger.LogWarning("Internal token request rejected for certificate-only principal {Principal}.", serviceName);
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var scopes = OpenParrotServicePrincipals.Scopes(config, serviceName);
            if (string.IsNullOrWhiteSpace(scopes))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var now = DateTimeOffset.UtcNow;
            var accessToken = jwtIssuer.IssueInternalServiceToken(serviceName, audience, scopes, now);
            var expiresAt = now.AddSeconds(OpenParrotJwt.InternalServiceTokenLifetimeSeconds(config));
            return Results.Ok(new InternalServiceTokenResponse(accessToken, expiresAt, serviceName, scopes, audience));
        })
        .WithName("IssueInternalServiceToken")
        .Produces<InternalServiceTokenResponse>()
        .WithOpenParrot(m =>
        {
            m.Summary = "Issue an internal service token";
            m.Description = "Service-to-service token issuer. Caller identity is derived exclusively from " +
                            "a validated, known mTLS client certificate. The request selects only a known " +
                            "destination audience; the returned JWT carries the caller's configured scopes.";
            m.Tags = new List<string> { "internal" };
            m.Internal = true;
        });
    }
}
