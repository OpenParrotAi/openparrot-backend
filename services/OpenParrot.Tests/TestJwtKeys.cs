using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using OpenParrot.Identity.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Tests;

internal static class TestJwtKeys
{
    public const string KeyId = "openparrot-tests";
    private static readonly string Root = CreateKeyMaterial();
    public static string VerificationKeySetPath => Path.Combine(Root, "jwks.json");
    public static string PrivateKeyPath => Path.Combine(Root, "private.pem");

    public static void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("OpenParrot:Identity:Jwt:SigningKey", string.Empty);
        builder.UseSetting("OpenParrot:Identity:Jwt:VerificationKeySetPath", VerificationKeySetPath);
        builder.UseSetting("OpenParrot:Identity:Jwt:PrivateKeyPath", PrivateKeyPath);
        builder.UseSetting("OpenParrot:Identity:Jwt:ActiveKeyId", KeyId);
    }

    public static IConfiguration WithKeys(IConfiguration config) => new ConfigurationBuilder()
        .AddConfiguration(config)
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:SigningKey"] = null,
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:PrivateKeyPath"] = PrivateKeyPath,
            ["OpenParrot:Identity:Jwt:ActiveKeyId"] = KeyId
        })
        .Build();

    private static string CreateKeyMaterial()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-test-jwt-{Environment.ProcessId}");
        Directory.CreateDirectory(root);
        using var rsa = RSA.Create(3072);
        File.WriteAllText(Path.Combine(root, "private.pem"), rsa.ExportRSAPrivateKeyPem());
        var parameters = rsa.ExportParameters(false);
        var jwks = new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    use = "sig",
                    alg = "RS256",
                    kid = KeyId,
                    n = Base64UrlEncoder.Encode(parameters.Modulus),
                    e = Base64UrlEncoder.Encode(parameters.Exponent)
                }
            }
        };
        File.WriteAllText(Path.Combine(root, "jwks.json"), JsonSerializer.Serialize(jwks));
        return root;
    }
}

internal static class TestJwt
{
    public static string IssueAccessToken(IConfiguration config, string userId, string email, string displayName, UserRole role, DateTimeOffset? issuedAt = null, int? lifetimeSeconds = null)
    {
        using var issuer = new JwtTokenIssuer(TestJwtKeys.WithKeys(config));
        return issuer.IssueAccessToken(userId, email, displayName, role, 1, issuedAt, lifetimeSeconds);
    }

    public static string IssueDelegatedToken(IConfiguration config, string subjectUserId, UserRole role, string authorizedParty, string targetAudience, IReadOnlyList<string> capabilities, IReadOnlyList<string>? resources, string certificateBinding, DateTimeOffset? issuedAt = null, int? lifetimeSeconds = null)
    {
        using var issuer = new JwtTokenIssuer(TestJwtKeys.WithKeys(config));
        return issuer.IssueDelegatedToken(subjectUserId, role, authorizedParty, targetAudience, capabilities, resources, certificateBinding, issuedAt, lifetimeSeconds);
    }

    public static string IssueInternalServiceToken(IConfiguration config, string principalName, string scopes, DateTimeOffset? issuedAt = null)
    {
        var target = config["OpenParrot:Security:InternalMesh:ServiceName"]
            ?? ResolveTarget(scopes);
        using var issuer = new JwtTokenIssuer(TestJwtKeys.WithKeys(config));
        return issuer.IssueInternalServiceToken(principalName, target, scopes, issuedAt);
    }

    private static string ResolveTarget(string scopes)
    {
        if (scopes.Contains("identity:", StringComparison.OrdinalIgnoreCase)) return OpenParrotServicePrincipals.Identity;
        if (scopes.Contains("egress:", StringComparison.OrdinalIgnoreCase)) return OpenParrotServicePrincipals.Egress;
        if (scopes.Contains("tool-runner:", StringComparison.OrdinalIgnoreCase)) return OpenParrotServicePrincipals.ToolRunner;
        if (scopes.Contains("route", StringComparison.OrdinalIgnoreCase)) return OpenParrotServicePrincipals.Route;
        if (scopes.Contains("session", StringComparison.OrdinalIgnoreCase) || scopes.Contains("questions", StringComparison.OrdinalIgnoreCase)) return OpenParrotServicePrincipals.Session;
        return OpenParrotServicePrincipals.Settings;
    }
}
