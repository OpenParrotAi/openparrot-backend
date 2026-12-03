using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Shared.Swagger;

/// <summary>
/// Swashbuckle <see cref="IOperationFilter"/> that reads
/// <see cref="OpenParrotOperationMetadata"/> from an endpoint's metadata
/// collection and mutates the generated <see cref="OpenApiOperation"/>
/// accordingly: tags, summary, description, security requirements,
/// <c>x-internal</c>, and <c>x-required-scopes</c> extensions.
/// </summary>
public sealed class OpenParrotOperationFilter : IOperationFilter
{
    public const string InternalExtension = "x-internal";
    public const string RequiredScopesExtension = "x-required-scopes";
    public const string PublicExtension = "x-public";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (operation is null || context is null)
        {
            return;
        }

        var endpointMetadata = context.ApiDescription?.ActionDescriptor?.EndpointMetadata;
        var metadata = endpointMetadata
            ?.OfType<OpenParrotOperationMetadata>()
            .FirstOrDefault();

        if (metadata is null)
        {
            // No annotation — leave the operation alone.
            return;
        }

        if (!string.IsNullOrWhiteSpace(metadata.Summary) && string.IsNullOrWhiteSpace(operation.Summary))
        {
            operation.Summary = metadata.Summary;
        }

        if (!string.IsNullOrWhiteSpace(metadata.Description) && string.IsNullOrWhiteSpace(operation.Description))
        {
            operation.Description = metadata.Description;
        }

        if (!string.IsNullOrWhiteSpace(metadata.OperationId) && string.IsNullOrWhiteSpace(operation.OperationId))
        {
            operation.OperationId = metadata.OperationId;
        }

        if (metadata.Tags is { Count: > 0 })
        {
            operation.Tags = metadata.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => new OpenApiTag { Name = t })
                .ToList();
        }

        var policy = endpointMetadata?.OfType<OpenParrotDeclaredEndpointPolicy>().SingleOrDefault();
        var requiredCapabilities = policy?.RequiredCapabilities ?? [];
        if (requiredCapabilities.Count > 0)
        {
            var scopeList = requiredCapabilities
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // Emit a custom extension listing the scopes (documentation aid).
            var array = new OpenApiArray();
            foreach (var scope in scopeList)
            {
                array.Add(new OpenApiString(scope));
            }
            operation.Extensions[RequiredScopesExtension] = array;

            // Append a security requirement pointing at the Bearer scheme so
            // Swagger UI's "Authorize" button works.
            var securityScheme = new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = OpenParrotSecuritySchemes.BearerId
                }
            };
            operation.Security ??= new List<OpenApiSecurityRequirement>();
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [securityScheme] = scopeList
            });

            // Append a machine-readable description listing the scopes.
            var scopeLine = "**Required OpenParrot scopes:** `" + string.Join("`, `", scopeList) + "`.";
            operation.Description = string.IsNullOrEmpty(operation.Description)
                ? scopeLine
                : operation.Description + "\n\n" + scopeLine;
        }

        if (policy?.Kind is OpenParrotEndpointPolicyKind.NamedInternalService or OpenParrotEndpointPolicyKind.LocalTransport or OpenParrotEndpointPolicyKind.DelegatedUserOrInternalService)
        {
            operation.Extensions[InternalExtension] = new OpenApiBoolean(true);
            var note = "**Internal service endpoint** — callable only via the internal mTLS mesh or by services holding a matching service principal.";
            operation.Description = string.IsNullOrEmpty(operation.Description)
                ? note
                : operation.Description + "\n\n" + note;
        }

        if (policy?.Kind == OpenParrotEndpointPolicyKind.Public)
        {
            operation.Extensions[PublicExtension] = new OpenApiBoolean(true);
            operation.Security = new List<OpenApiSecurityRequirement>(); // explicit empty list
        }

    }
}
