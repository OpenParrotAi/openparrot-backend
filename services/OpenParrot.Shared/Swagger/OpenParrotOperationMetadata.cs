using System.Collections.Generic;

namespace OpenParrot.Shared.Swagger;

/// <summary>
/// Declarative metadata attached to an OpenParrot minimal-API endpoint so that
/// the Swashbuckle <c>IOperationFilter</c> chain can emit a high-quality
/// OpenAPI document without each service having to hand-write
/// <c>OpenApiOperation</c> mutations.
///
/// All members are optional. The fluent entry point is
/// <see cref="OpenParrotEndpointExtensions.WithOpenParrot"/>; it stores an
/// instance of this class on the endpoint's metadata collection, which is
/// later read by <c>OpenParrotOperationFilter</c>.
/// </summary>
public sealed class OpenParrotOperationMetadata
{
    /// <summary>One-line summary shown in Swagger UI listing.</summary>
    public string? Summary { get; set; }

    /// <summary>Longer description; supports Markdown.</summary>
    public string? Description { get; set; }

    /// <summary>OpenAPI tags. Order is preserved.</summary>
    public IList<string> Tags { get; set; } = new List<string>();

    /// <summary>OpenParrot security scopes required to call this endpoint (e.g. "agents:read").</summary>
    public IList<string> RequiredScopes { get; set; } = new List<string>();

    /// <summary>True for endpoints intended for inter-service calls only.</summary>
    public bool Internal { get; set; }

    /// <summary>True for endpoints callable without any authentication.</summary>
    public bool Public { get; set; }

    /// <summary>True when only an authenticated administrator may call the endpoint.</summary>
    public bool AdminOnly { get; set; }

    /// <summary>
    /// Optional exact allowlist for an internal endpoint. An empty list means
    /// that the endpoint's dedicated executable filter performs the narrower
    /// service authorization.
    /// </summary>
    public IList<string> AllowedInternalServices { get; set; } = new List<string>();

    /// <summary>Optional override for the operationId (otherwise taken from the route).</summary>
    public string? OperationId { get; set; }

}
