using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace OpenParrot.Shared.Swagger;

/// <summary>
/// Swashbuckle <see cref="IOperationFilter"/> that detects
/// <see cref="IFormFile"/> parameters and converts the request body schema
/// to <c>multipart/form-data</c> with per-part schemas. Without this,
/// Swashbuckle would emit a single opaque body parameter for file uploads
/// and the spec would be useless to consumer generators.
/// </summary>
public sealed class OpenParrotMultipartFormOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (operation is null || context is null)
        {
            return;
        }

        var formFileParams = context.ApiDescription?.ParameterDescriptions
            ?.Where(p => p.ParameterDescriptor?.ParameterType == typeof(IFormFile)
                      || p.ParameterDescriptor?.ParameterType == typeof(IFormFileCollection)
                      || p.ParameterDescriptor?.ParameterType == typeof(IFormFile[]))
            .ToList();

        if (formFileParams is null || formFileParams.Count == 0)
        {
            return;
        }

        var schema = new OpenApiSchema
        {
            Type = "object",
            Properties = new Dictionary<string, OpenApiSchema>(StringComparer.Ordinal),
            Required = new HashSet<string>(StringComparer.Ordinal)
        };

        foreach (var p in formFileParams)
        {
            var name = p.Name ?? "file";
            schema.Properties[name] = new OpenApiSchema
            {
                Type = "string",
                Format = "binary"
            };
            if (p.IsRequired)
            {
                schema.Required.Add(name);
            }
        }

        // Augment other non-file form parameters (e.g. cropX, cropY) as siblings.
        var otherFormParams = context.ApiDescription!.ParameterDescriptions
            .Where(p => p.Source != null
                     && p.ParameterDescriptor?.ParameterType != typeof(IFormFile)
                     && p.ParameterDescriptor?.ParameterType != typeof(IFormFileCollection)
                     && p.ParameterDescriptor?.ParameterType != typeof(IFormFile[])
                     && formFileParams.All(f => f.Name != p.Name))
            .ToList();

        foreach (var p in otherFormParams)
        {
            if (string.IsNullOrEmpty(p.Name) || p.Source?.Id != "Form")
            {
                continue;
            }
            var memberSchema = new OpenApiSchema();
            memberSchema.Type = MapJsonTypeToOpenApiType(p.Type);
            schema.Properties[p.Name] = memberSchema;
            if (p.IsRequired)
            {
                schema.Required.Add(p.Name);
            }
        }

        // Remove any prior request body so we don't double up.
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
            {
                ["multipart/form-data"] = new OpenApiMediaType { Schema = schema }
            }
        };

        // Remove the file parameters from the query/path list — they're now in the body.
        if (operation.Parameters is not null)
        {
            var removeNames = formFileParams
                .Where(p => !string.IsNullOrEmpty(p.Name))
                .Select(p => p.Name!)
                .ToHashSet(StringComparer.Ordinal);
            for (int i = operation.Parameters.Count - 1; i >= 0; i--)
            {
                if (removeNames.Contains(operation.Parameters[i].Name))
                {
                    operation.Parameters.RemoveAt(i);
                }
            }
        }
    }

    private static string MapJsonTypeToOpenApiType(Type? type)
    {
        if (type is null)
        {
            return "string";
        }
        if (type == typeof(string)) return "string";
        if (type == typeof(bool)) return "boolean";
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)) return "integer";
        if (type == typeof(float) || type == typeof(double) || type == typeof(decimal)) return "number";
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset)) return "string";
        if (type.IsEnum) return "string";
        return "string";
    }
}
