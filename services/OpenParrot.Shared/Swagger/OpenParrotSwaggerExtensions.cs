using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace OpenParrot.Shared.Swagger;

/// <summary>
/// One-call helper that wires up the standard OpenParrot Swagger
/// configuration on an <see cref="IServiceCollection"/>. Each service
/// invokes this once during startup so the generated OpenAPI document is
/// consistent across all HTTP backends.
/// </summary>
public static class OpenParrotSwaggerExtensions
{
    /// <summary>
    /// Register Swashbuckle with the OpenParrot defaults: Bearer JWT,
    /// client API key, internal mTLS, the three OpenParrot operation
    /// filters, and document filter. The caller is expected to have
    /// already gated this on a development-environment or feature flag.
    /// </summary>
    /// <param name="services">DI service collection.</param>
    /// <param name="serviceTitle">Title for the OpenAPI document (e.g. "OpenParrot.Identity").</param>
    /// <param name="serviceVersion">Version string (e.g. "v1").</param>
    /// <param name="description">Optional multi-line description for the document Info block.</param>
    public static IServiceCollection AddOpenParrotSwagger(
        this IServiceCollection services,
        string serviceTitle,
        string serviceVersion = "v1",
        string? description = null)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc(serviceVersion, new OpenApiInfo
            {
                Title = serviceTitle,
                Version = serviceVersion,
                Description = description
                    ?? $"HTTP API for the {serviceTitle} service. " +
                        "Authentication is via a Bearer JWT issued by the Identity service; " +
                        "see `Authorize` in the UI to set the token. Internal routes are tagged `x-internal`.",
                Contact = new OpenApiContact
                {
                    Name = "OpenParrot",
                    Url = new Uri("https://openparrot.local")
                }
            });

            // ---- security schemes ----
            c.AddSecurityDefinition(OpenParrotSecuritySchemes.BearerId, new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "OpenParrot JWT. Obtain one from `POST /api/identity/auth/login` (claim: `scopes`, space-separated)."
            });

            c.AddSecurityDefinition(OpenParrotSecuritySchemes.ClientApiKeyId, new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = "X-OpenParrot-ApiKey",
                Description = "API key used by trusted OpenParrot integrations."
            });

            c.AddSecurityDefinition(OpenParrotSecuritySchemes.InternalMeshId, new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "mtls",
                Description = "Internal mTLS — services authenticate via client certificates at the mesh boundary. " +
                              "Consumed automatically by the mesh; no manual header is set."
            });

            // Default top-level security requirement. Endpoints that set
            // `RequiredScopes` add their own. Marking one with `Public` clears it.
            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = OpenParrotSecuritySchemes.BearerId
                    }
                }] = Array.Empty<string>()
            });

            c.OperationFilter<OpenParrotOperationFilter>();
            c.OperationFilter<OpenParrotMultipartFormOperationFilter>();
            c.DocumentFilter<OpenParrotDocumentFilter>();

            // Some DTOs are records with `init`-only properties; this helps
            // Swashbuckle pick up correct required flags.
            c.SupportNonNullableReferenceTypes();
        });

        return services;
    }
}
