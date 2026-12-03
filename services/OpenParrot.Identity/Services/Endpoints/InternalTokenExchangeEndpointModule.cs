using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Exchanges a user access token for a short-lived, audience-bound delegated
/// token. The calling service is derived exclusively from its validated mTLS
/// certificate; user identity and role are derived exclusively from the
/// validated subject token.
/// </summary>
internal sealed class InternalTokenExchangeEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/identity/internal/token-exchange", async (
            HttpContext httpContext,
            InternalTokenExchangeRequest request,
            IConfiguration config,
            JwtTokenIssuer jwtIssuer,
            IAccessTokenStateService tokenState,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("OpenParrot.Identity.TokenExchange");
            if (!OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(
                    httpContext,
                    config,
                    out var callerService,
                    out var callerError)
                || string.IsNullOrWhiteSpace(callerService)
                || !OpenParrotInternalMeshTls.HasValidatedClientCertificate(httpContext)
                || !OpenParrotInternalMeshTls.TryGetClientCertificateBinding(httpContext, out var certificateBinding)
                || string.IsNullOrWhiteSpace(certificateBinding))
            {
                logger.LogWarning("Delegated token exchange rejected: {Reason}", callerError ?? "trusted named mTLS caller required");
                return Results.Json(new { error = "A trusted named mTLS service caller is required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var subjectToken = NormalizeBearerToken(request.SubjectToken);
            if (string.IsNullOrWhiteSpace(subjectToken)
                || !OpenParrotJwt.TryValidateUser(subjectToken, config, out var subjectPrincipal)
                || subjectPrincipal is null
                || !subjectPrincipal.HasClaim(OpenParrotJwt.ClaimPrincipalKind, OpenParrotPrincipalKind.User.ToString()))
            {
                return Results.Json(new { error = "A valid end-user subject token is required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var subject = subjectPrincipal.FindFirst(OpenParrotJwt.ClaimUserId)?.Value;
            var roleClaim = subjectPrincipal.FindFirst(OpenParrotJwt.ClaimRole)?.Value;
            var versionClaim = subjectPrincipal.FindFirst(OpenParrotJwt.ClaimSecurityVersion)?.Value;
            var jti = subjectPrincipal.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti)?.Value;
            if (string.IsNullOrWhiteSpace(subject)
                || !Enum.TryParse<UserRole>(roleClaim, true, out var role)
                || !long.TryParse(versionClaim, out var securityVersion)
                || string.IsNullOrWhiteSpace(jti))
            {
                return Results.Json(new { error = "The subject token does not contain a valid user identity and role." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var liveState = await tokenState.IntrospectAsync(
                new AccessTokenIntrospectionRequest(subject, securityVersion, jti),
                httpContext.RequestAborted);
            if (!liveState.Active)
            {
                return Results.Unauthorized();
            }

            var targetAudience = request.TargetAudience?.Trim().ToLowerInvariant();
            if (targetAudience is not (OpenParrotServicePrincipals.Settings
                or OpenParrotServicePrincipals.Route
                or OpenParrotServicePrincipals.Session
                or OpenParrotServicePrincipals.Workspace))
            {
                return Results.BadRequest(new { error = "TargetAudience must be settings, route, session, or workspace." });
            }

            var allowlist = OpenParrotCapabilities.DelegatableBy(callerService);
            var capabilities = (request.RequestedCapabilities ?? [])
                .Where(capability => !string.IsNullOrWhiteSpace(capability))
                .Select(capability => capability.Trim().Replace('.', ':'))
                .Where(allowlist.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(capability => capability, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (capabilities.Length == 0)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var resources = new List<string> { $"user:{subject}" };
            if (role == UserRole.Admin
                && !string.IsNullOrWhiteSpace(request.UserId)
                && !string.Equals(request.UserId, subject, StringComparison.Ordinal))
            {
                resources.Add($"user:{request.UserId.Trim()}");
            }
            if (!string.IsNullOrWhiteSpace(request.AgentId))
            {
                resources.Add($"agent:{request.AgentId.Trim()}");
            }
            if (!string.IsNullOrWhiteSpace(request.RunId))
            {
                resources.Add($"run:{request.RunId.Trim()}");
            }
            if (!string.IsNullOrWhiteSpace(request.WorkspaceId)
                && Guid.TryParse(request.WorkspaceId, out var workspaceId))
            {
                resources.Add($"workspace:{workspaceId:D}");
            }

            var now = DateTimeOffset.UtcNow;
            var accessToken = jwtIssuer.IssueDelegatedToken(
                subject,
                role,
                callerService,
                targetAudience,
                capabilities,
                resources,
                certificateBinding,
                now);
            var expiresAt = now.AddSeconds(Math.Min(OpenParrotJwt.InternalServiceTokenLifetimeSeconds(config), 120));
            return Results.Ok(new InternalTokenExchangeResponse(
                accessToken,
                expiresAt,
                subject,
                role,
                callerService,
                targetAudience,
                capabilities,
                resources));
        })
        .WithName("ExchangeInternalDelegatedToken")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Exchange a user token for an audience-bound delegated token";
            metadata.Description = "Internal mTLS-only OBO exchange. Identity derives the service caller, user subject, and role from validated credentials and intersects requested capabilities with the caller allowlist.";
            metadata.Tags = ["internal"];
            metadata.Internal = true;
        });
    }

    private static string? NormalizeBearerToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var normalized = token.Trim();
        return normalized.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? normalized["Bearer ".Length..].Trim()
            : normalized;
    }
}
