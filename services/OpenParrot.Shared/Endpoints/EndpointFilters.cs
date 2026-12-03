using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Security;

namespace OpenParrot.Shared.Endpoints;

/// <summary>
/// Reusable endpoint filters that replace the duplicated auth / principal
/// boilerplate that historically opened every inline handler in
/// <c>Program.cs</c>. Filters run before the handler and can short-circuit
/// with a typed <see cref="IResult"/>.
/// </summary>
public static class EndpointFilters
{
    /// <summary>
    /// Enforces that the incoming principal carries one of the supplied OAuth scopes.
    /// Stamps the resolved principal onto <see cref="HttpContext.Items"/>
    /// under <see cref="OpenParrotPrincipal.HttpContextKey"/> so handlers do
    /// not have to re-parse the bearer / API key.
    /// </summary>
    public static IEndpointConventionBuilder RequireScope(this IEndpointConventionBuilder builder, string requiredScope, params string[] alternativeScopes)
    {
        string[] acceptedScopes = [requiredScope, .. alternativeScopes];
        builder.WithMetadata(new OpenParrotExecutableAuthorizationPolicy(
            "scope",
            acceptedScopes,
            AdminOnly: false,
            AllowedInternalServices: []));
        return builder.AddEndpointFilterFactory((_, next) =>
            async invocationContext =>
            {
                var httpContext = invocationContext.HttpContext;
                var config = httpContext.RequestServices.GetService(typeof(IConfiguration)) as IConfiguration;
                if (config is null)
                {
                    return Results.Problem("IConfiguration is not available in the request scope.");
                }

                IResult? authResult = null;
                foreach (var scope in acceptedScopes)
                {
                    authResult = OpenParrotSecurity.Authorize(httpContext, config, scope);
                    if (authResult is null) return await next(invocationContext);
                }
                return authResult!;
            });
    }

    /// <summary>
    /// Enforces a downstream gateway boundary: client-facing calls require a
    /// Connect-delegated user actor, while explicitly allowlisted service and
    /// legacy development principals may call the internal projection.
    /// Resource-specific bindings remain the responsibility of the endpoint.
    /// </summary>
    public static IEndpointConventionBuilder RequireGatewayCapability(
        this IEndpointConventionBuilder builder,
        string requiredCapability,
        bool adminOnly = false,
        params string[] allowedInternalServices)
    {
        builder.WithMetadata(new OpenParrotExecutableAuthorizationPolicy(
            "gateway-capability",
            [requiredCapability],
            adminOnly,
            allowedInternalServices));
        return builder.AddEndpointFilterFactory((_, next) =>
            async invocationContext =>
            {
                var httpContext = invocationContext.HttpContext;
                var config = httpContext.RequestServices.GetService(typeof(IConfiguration)) as IConfiguration;
                if (config is null)
                {
                    return Results.Problem("IConfiguration is not available in the request scope.");
                }

                var denied = OpenParrotSecurity.AuthorizeGatewayCapability(
                    httpContext,
                    config,
                    requiredCapability,
                    adminOnly,
                    allowedInternalServices);
                return denied is null ? await next(invocationContext) : denied;
            });
    }

    /// <summary>
    /// Enforces the Settings service's dual-principal boundary: client-facing
    /// operations require a Connect-delegated user actor, while runtime
    /// operations require an explicitly named service. A direct user/admin
    /// JWT and a bare or unrelated internal service token are rejected.
    /// </summary>
    public static IEndpointConventionBuilder RequireSettingsCapability(
        this IEndpointConventionBuilder builder,
        string requiredCapability,
        bool adminOnly = false,
        params string[] allowedInternalServices)
    {
        builder.WithMetadata(new OpenParrotExecutableAuthorizationPolicy(
            "settings-capability",
            [requiredCapability],
            adminOnly,
            allowedInternalServices));
        return builder.AddEndpointFilterFactory((_, next) =>
            async invocationContext =>
            {
                var httpContext = invocationContext.HttpContext;
                var config = httpContext.RequestServices.GetService(typeof(IConfiguration)) as IConfiguration;
                if (config is null)
                {
                    return Results.Problem("IConfiguration is not available in the request scope.");
                }

                var authResult = OpenParrotSecurity.Authorize(httpContext, config, requiredCapability);
                if (authResult is not null)
                {
                    return authResult;
                }

                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User)
                {
                    if (!principal.IsDelegated
                        || !string.Equals(principal.AuthorizedParty, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                        || (adminOnly && !principal.IsAdmin))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return await next(invocationContext);
                }

                if (principal?.Kind != OpenParrotPrincipalKind.Internal)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var legacyDevelopmentCaller = string.Equals(principal.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase)
                    && OpenParrotSecurity.AllowLegacyInternalApiKey(
                        config,
                        httpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostEnvironment)) as Microsoft.Extensions.Hosting.IHostEnvironment);
                if (!legacyDevelopmentCaller
                    && !allowedInternalServices.Contains(principal.PrincipalName, StringComparer.OrdinalIgnoreCase))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                return await next(invocationContext);
            });
    }

    /// <summary>
    /// Variant for a resource that has both a delegated client capability and
    /// a separate named-service runtime projection.
    /// </summary>
    public static IEndpointConventionBuilder RequireSettingsCapabilityOrRuntime(
        this IEndpointConventionBuilder builder,
        string delegatedCapability,
        string runtimeCapability,
        bool adminOnly = false,
        params string[] allowedInternalServices)
    {
        builder.WithMetadata(new OpenParrotExecutableAuthorizationPolicy(
            "settings-capability-or-runtime",
            [delegatedCapability, runtimeCapability],
            adminOnly,
            allowedInternalServices));
        return builder.AddEndpointFilterFactory((_, next) =>
            async invocationContext =>
            {
                var httpContext = invocationContext.HttpContext;
                var config = httpContext.RequestServices.GetService(typeof(IConfiguration)) as IConfiguration;
                if (config is null)
                {
                    return Results.Problem("IConfiguration is not available in the request scope.");
                }

                var authResult = OpenParrotSecurity.Authorize(httpContext, config, delegatedCapability);
                if (authResult is not null)
                {
                    authResult = OpenParrotSecurity.Authorize(httpContext, config, runtimeCapability);
                }
                if (authResult is not null)
                {
                    return authResult;
                }

                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User)
                {
                    return principal.IsDelegated
                        && string.Equals(principal.AuthorizedParty, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                        && (!adminOnly || principal.IsAdmin)
                            ? await next(invocationContext)
                            : Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (principal?.Kind != OpenParrotPrincipalKind.Internal)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var legacyDevelopmentCaller = string.Equals(principal.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase)
                    && OpenParrotSecurity.AllowLegacyInternalApiKey(
                        config,
                        httpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostEnvironment)) as Microsoft.Extensions.Hosting.IHostEnvironment);
                return legacyDevelopmentCaller
                    || allowedInternalServices.Contains(principal.PrincipalName, StringComparer.OrdinalIgnoreCase)
                        ? await next(invocationContext)
                        : Results.StatusCode(StatusCodes.Status403Forbidden);
            });
    }

    /// <summary>
    /// Looks up the effective user id for the request, falling back to the
    /// <paramref name="requestedUserIdQueryKey"/> query parameter when the
    /// caller is an admin / internal principal. Stamps the resolved value
    /// onto <see cref="HttpContext.Items"/> under
    /// <see cref="ResolvedEffectiveUserIdKey"/> so handlers can read it
    /// without re-running the lookup.
    /// </summary>
    public static IEndpointConventionBuilder RequireEffectiveUserId(
        this IEndpointConventionBuilder builder,
        string? requestedUserIdQueryKey = "userId")
    {
        return builder.AddEndpointFilterFactory((_, next) =>
            async invocationContext =>
            {
                var httpContext = invocationContext.HttpContext;
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal is null)
                {
                    return Results.Unauthorized();
                }

                string? requested = null;
                if (!string.IsNullOrEmpty(requestedUserIdQueryKey)
                    && httpContext.Request.Query.TryGetValue(requestedUserIdQueryKey, out var queryValue))
                {
                    requested = queryValue.ToString();
                }

                var effective = ResolveEffectiveUserId(principal, requested);
                if (string.IsNullOrWhiteSpace(effective))
                {
                    return Results.BadRequest($"{requestedUserIdQueryKey ?? "userId"} is required.");
                }

                httpContext.Items[ResolvedEffectiveUserIdKey] = effective;
                return await next(invocationContext);
            });
    }

    /// <summary>
    /// Resolves the <see cref="OpenParrotPrincipal"/> for the current request.
    /// Exposed for handlers that need the principal without re-running auth.
    /// </summary>
    public static OpenParrotPrincipal? GetPrincipal(HttpContext httpContext) =>
        OpenParrotPrincipal.From(httpContext);

    /// <summary>Key under which the resolved effective userId is stashed.</summary>
    public const string ResolvedEffectiveUserIdKey = "OpenParrot.Shared.ResolvedEffectiveUserId";

    private static string? ResolveEffectiveUserId(OpenParrotPrincipal? principal, string? requestedUserId)
    {
        if (principal?.Kind == OpenParrotPrincipalKind.User && !string.IsNullOrWhiteSpace(principal.UserId))
        {
            return principal.IsAdmin
                ? (string.IsNullOrWhiteSpace(requestedUserId) ? principal.UserId : requestedUserId)
                : principal.UserId;
        }

        return requestedUserId?.Trim();
    }
}

/// <summary>
/// Machine-readable inventory of the executable authorization filter attached
/// to an endpoint. OpenAPI metadata remains descriptive; tests inspect this
/// separate marker so documentation cannot substitute for runtime policy.
/// </summary>
public sealed record OpenParrotExecutableAuthorizationPolicy(
    string PolicyKind,
    IReadOnlyList<string> RequiredCapabilities,
    bool AdminOnly,
    IReadOnlyList<string> AllowedInternalServices);

public enum OpenParrotEndpointPolicyKind
{
    Public,
    Authenticated,
    Administrator,
    NamedInternalService,
    LocalTransport,
    DelegatedUserOrInternalService
}

/// <summary>
/// The single security declaration for an endpoint. The declaration installs
/// an endpoint filter, is checked by the default-deny middleware, and is the
/// sole source for OpenAPI security projection.
/// </summary>
public sealed record OpenParrotDeclaredEndpointPolicy(
    OpenParrotEndpointPolicyKind Kind,
    IReadOnlyList<string> RequiredCapabilities,
    IReadOnlyList<string> AllowedInternalServices);
