namespace OpenParrot.Shared.Swagger;

/// <summary>
/// Constants for the named Swagger security schemes used by OpenParrot
/// services. Centralised here so the <see cref="OpenParrotOperationFilter"/>
/// and each service's <c>AddSwaggerGen</c> configuration stay in sync.
/// </summary>
public static class OpenParrotSecuritySchemes
{
    /// <summary>OpenParrot JWT issued by <c>/api/identity/auth/login</c> (claim: <c>scopes</c>).</summary>
    public const string BearerId = "Bearer";

    /// <summary>API key used by trusted OpenParrot integrations (header <c>X-OpenParrot-ApiKey</c>).</summary>
    public const string ClientApiKeyId = "ClientApiKey";

    /// <summary>Internal mTLS — services authenticate via client certificates at the mesh boundary.</summary>
    public const string InternalMeshId = "InternalMesh";

}
