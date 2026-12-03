using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;

namespace OpenParrot.Shared.Swagger;

/// <summary>
/// Fluent helpers that attach <see cref="OpenParrotOperationMetadata"/> to a
/// minimal-API endpoint via <c>WithMetadata</c>. The metadata is later read
/// by the Swashbuckle <c>OpenParrotOperationFilter</c> to populate tags,
/// summary, description, security requirements, and the
/// <c>x-internal</c>/<c>x-required-scopes</c> extensions.
/// </summary>
public static class OpenParrotEndpointExtensions
{
    /// <summary>
    /// Attach a fully-populated <see cref="OpenParrotOperationMetadata"/> block
    /// to the endpoint. This is the single annotation call used throughout
    /// the OpenParrot services.
    /// </summary>
    public static TBuilder WithOpenParrot<TBuilder>(
        this TBuilder builder,
        Action<OpenParrotOperationMetadata> configure)
        where TBuilder : IEndpointConventionBuilder
    {
        var metadata = new OpenParrotOperationMetadata();
        configure(metadata);
        return ApplyExecutableDeclaration(builder, metadata);
    }

    /// <summary>
    /// Attach a pre-built <see cref="OpenParrotOperationMetadata"/> instance.
    /// Useful for sharing one descriptor across multiple endpoints.
    /// </summary>
    public static TBuilder WithOpenParrot<TBuilder>(
        this TBuilder builder,
        OpenParrotOperationMetadata metadata)
        where TBuilder : IEndpointConventionBuilder
    {
        return ApplyExecutableDeclaration(builder, metadata);
    }

    /// <summary>
    /// Attach the "internal" flag without any other metadata — useful for
    /// grouping runtime-only endpoints.
    /// </summary>
    public static TBuilder MarkOpenParrotInternal<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        return ApplyExecutableDeclaration(builder, new OpenParrotOperationMetadata { Internal = true });
    }

    /// <summary>
    /// Mark the endpoint as requiring no authentication. Surfaces in the spec
    /// as an explicit <c>security: []</c> override so consumers can tell it
    /// apart from "auth required but no scheme inferred".
    /// </summary>
    public static TBuilder MarkOpenParrotPublic<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        return ApplyExecutableDeclaration(builder, new OpenParrotOperationMetadata { Public = true });
    }

    /// <summary>
    /// Classifies an endpoint whose authority is supplied by a protected local
    /// transport such as the ToolRunner Unix socket. TCP callers are denied.
    /// </summary>
    public static TBuilder MarkOpenParrotLocalTransport<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        var metadata = new OpenParrotOperationMetadata { Internal = true };
        var policy = new OpenParrotDeclaredEndpointPolicy(
            OpenParrotEndpointPolicyKind.LocalTransport,
            [],
            []);
        builder.WithMetadata(metadata, policy);
        builder.AddEndpointFilterFactory((_, next) => async invocationContext =>
        {
            if (invocationContext.HttpContext.Connection.RemoteIpAddress is not null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            return await next(invocationContext);
        });
        return builder;
    }

    private static TBuilder ApplyExecutableDeclaration<TBuilder>(
        TBuilder builder,
        OpenParrotOperationMetadata metadata)
        where TBuilder : IEndpointConventionBuilder
    {
        if (metadata.Public && (metadata.Internal || metadata.AdminOnly || metadata.RequiredScopes.Count > 0))
        {
            throw new InvalidOperationException("A public endpoint cannot also require authentication or internal service authority.");
        }
        if (metadata.Internal && metadata.AdminOnly)
        {
            throw new InvalidOperationException("An endpoint cannot be both administrator-only and internal-service-only.");
        }

        var policy = new OpenParrotDeclaredEndpointPolicy(
            metadata.Public
                ? OpenParrotEndpointPolicyKind.Public
                : metadata.Internal
                    ? OpenParrotEndpointPolicyKind.NamedInternalService
                    : metadata.AdminOnly
                        ? OpenParrotEndpointPolicyKind.Administrator
                        : OpenParrotEndpointPolicyKind.Authenticated,
            metadata.RequiredScopes
                .Where(static scope => !string.IsNullOrWhiteSpace(scope))
                .Select(static scope => scope.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            metadata.AllowedInternalServices
                .Where(static service => !string.IsNullOrWhiteSpace(service))
                .Select(static service => service.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());

        var effectivePolicy = policy;
        builder.WithMetadata(metadata, policy);
        // The /api/admin namespace is itself an executable administrator
        // descriptor. Normalize older endpoint modules at build time so an
        // omitted descriptive AdminOnly flag cannot weaken runtime policy or
        // produce mismatched OpenAPI security metadata.
        builder.Add(endpointBuilder =>
        {
            // Internal gateway projections may also accept Connect-delegated users.
            // Their executable filter enforces the actor, admin role and named services.
            var resourcePolicy = endpointBuilder.Metadata.OfType<OpenParrotExecutableAuthorizationPolicy>()
                .LastOrDefault(p => p.PolicyKind is
                    "gateway-capability" or
                    "settings-capability" or
                    "settings-capability-or-runtime");
            if (policy.Kind == OpenParrotEndpointPolicyKind.NamedInternalService && resourcePolicy is not null)
            {
                endpointBuilder.Metadata.Remove(policy);
                effectivePolicy = policy with { Kind = OpenParrotEndpointPolicyKind.DelegatedUserOrInternalService };
                endpointBuilder.Metadata.Add(effectivePolicy);
                return;
            }

            if (endpointBuilder is not RouteEndpointBuilder route
                || route.RoutePattern.RawText is not { } pattern
                || !pattern.StartsWith("/api/admin", StringComparison.OrdinalIgnoreCase)
                || policy.Kind != OpenParrotEndpointPolicyKind.Authenticated)
            {
                return;
            }
            endpointBuilder.Metadata.Remove(policy);
            metadata.AdminOnly = true;
            effectivePolicy = policy with { Kind = OpenParrotEndpointPolicyKind.Administrator };
            endpointBuilder.Metadata.Add(effectivePolicy);
        });
        builder.AddEndpointFilterFactory((factoryContext, next) =>
            async invocationContext =>
            {
                var context = invocationContext.HttpContext;
                if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.Public)
                {
                    return await next(invocationContext);
                }

                if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.LocalTransport)
                {
                    return context.Connection.RemoteIpAddress is null
                        ? await next(invocationContext)
                        : Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var configuration = context.RequestServices.GetService(typeof(IConfiguration)) as IConfiguration;
                if (configuration is null)
                {
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                }

                // A descriptor's capabilities are accepted alternatives. This matches
                // the existing route handlers (for example questions may be answered
                // with the purpose capability or a legacy channel-write capability)
                // and OpenAPI's OAuth scope projection. Administrator policy is a
                // distinct authority class and never depends on resource scopes.
                if (effectivePolicy.Kind != OpenParrotEndpointPolicyKind.Administrator
                    && effectivePolicy.RequiredCapabilities.Count > 0)
                {
                    IResult? denied = null;
                    var authorized = false;
                    foreach (var scope in effectivePolicy.RequiredCapabilities)
                    {
                        denied = OpenParrotSecurity.Authorize(context, configuration, scope);
                        if (denied is null)
                        {
                            authorized = true;
                            break;
                        }
                    }
                    if (!authorized) return denied ?? Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                else if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.Administrator)
                {
                    // Authenticate and materialize the principal using a scope
                    // carried by every administrator role. The role check below
                    // remains the actual administrator authorization decision.
                    var denied = OpenParrotSecurity.Authorize(
                        context,
                        configuration,
                        OpenParrotSecurity.ScopeIdentityRead);
                    if (denied is not null) return denied;
                }

                var principal = OpenParrotPrincipal.From(context);
                if (principal is null)
                {
                    // Identity's token-minting endpoints are authenticated directly by
                    // their mutually authenticated transport. They intentionally have no
                    // bearer token yet, so resolve the already-validated leaf identity
                    // before applying the named-service allowlist.
                    if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.NamedInternalService
                        && OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(
                            context,
                            configuration,
                            out var certificatePrincipal,
                            out var certificateError)
                        && !string.IsNullOrWhiteSpace(certificatePrincipal))
                    {
                        if (effectivePolicy.AllowedInternalServices.Count > 0
                            && !effectivePolicy.AllowedInternalServices.Contains(
                                certificatePrincipal,
                                StringComparer.OrdinalIgnoreCase))
                        {
                            return Results.StatusCode(StatusCodes.Status403Forbidden);
                        }

                        return await next(invocationContext);
                    }

                return Results.Json(
                    new { error = "internal_service_authentication_required" },
                    statusCode: StatusCodes.Status401Unauthorized);
                }
                if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.Administrator
                    && (principal.Kind != OpenParrotPrincipalKind.User || !principal.IsAdmin))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.NamedInternalService)
                {
                    if (principal.Kind != OpenParrotPrincipalKind.Internal)
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }
                    if (effectivePolicy.AllowedInternalServices.Count > 0
                        && !effectivePolicy.AllowedInternalServices.Contains(principal.PrincipalName, StringComparer.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }
                }

                if (effectivePolicy.Kind == OpenParrotEndpointPolicyKind.DelegatedUserOrInternalService
                    && principal.Kind != OpenParrotPrincipalKind.Internal
                    && !principal.IsDelegated)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                return await next(invocationContext);
            });
        return builder;
    }
}
