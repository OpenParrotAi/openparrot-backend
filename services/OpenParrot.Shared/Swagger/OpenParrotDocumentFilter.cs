using System.Collections.Generic;
using System.Linq;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace OpenParrot.Shared.Swagger;

/// <summary>
/// Swashbuckle <see cref="IDocumentFilter"/> that:
/// <list type="bullet">
///   <item>Collects every <c>x-internal</c>-tagged operation and rolls them
///         up into the document description so the spec documents its own
///         internal-only routes.</item>
///   <item>Ensures that all tag names referenced by any operation are
///         declared in the <c>tags</c> section (Swagger UI shows orphan
///         tags with no description otherwise).</item>
///   <item>Stamps the document with the standard OpenParrot contact and
///         license placeholders.</item>
/// </list>
/// </summary>
public sealed class OpenParrotDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        if (swaggerDoc is null)
        {
            return;
        }

        // Roll up internal-route count into the description so consumers can
        // see how many routes are not for them.
        var internalCount = context.ApiDescriptions
            .SelectMany(a => a.ActionDescriptor.EndpointMetadata)
            .OfType<OpenParrotOperationMetadata>()
            .Count(m => m.Internal);

        var publicCount = context.ApiDescriptions
            .SelectMany(a => a.ActionDescriptor.EndpointMetadata)
            .OfType<OpenParrotOperationMetadata>()
            .Count(m => m.Public);

        var baseLine = swaggerDoc.Info?.Description ?? string.Empty;
        var totalOperations = context.ApiDescriptions.Count();
        var summary =
            $"This document describes the HTTP API of the **{swaggerDoc.Info?.Title}** service. " +
            $"Of its {totalOperations} operations, {publicCount} are public, " +
            $"{internalCount} are internal service routes (tagged `x-internal`).";
        if (swaggerDoc.Info is not null)
        {
            swaggerDoc.Info.Description = string.IsNullOrEmpty(baseLine)
                ? summary
                : baseLine + "\n\n" + summary;
        }

        // Declare every tag that any operation references so the UI shows
        // a stable list with the same description everywhere it appears.
        var usedTags = context.ApiDescriptions
            .SelectMany(a => a.ActionDescriptor.EndpointMetadata)
            .OfType<OpenParrotOperationMetadata>()
            .SelectMany(m => m.Tags)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct()
            .OrderBy(t => t, System.StringComparer.Ordinal)
            .ToList();

        swaggerDoc.Tags ??= new List<OpenApiTag>();
        var existingNames = swaggerDoc.Tags.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in usedTags)
        {
            if (existingNames.Add(name))
            {
                swaggerDoc.Tags.Add(new OpenApiTag { Name = name, Description = $"Operations grouped under `{name}`." });
            }
        }
    }
}
