using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace OpenParrot.Shared.Security;

/// <summary>
/// JWT contract and public-key validation shared by OpenParrot services.
/// Signing lives in OpenParrot.Identity; consumers receive only a public JWKS bundle.
/// </summary>
public static class OpenParrotJwt
{
    public const string DefaultIssuer = "openparrot.identity";
    public const int DefaultAccessTokenLifetimeSeconds = 60 * 30;
    public const int DefaultRefreshTokenLifetimeSeconds = 60 * 60 * 24 * 30;
    public const int DefaultInternalServiceTokenLifetimeSeconds = 60 * 5;

    public const string UserTokenType = "openparrot-user+jwt";
    public const string ServiceTokenType = "openparrot-service+jwt";
    public const string DelegatedTokenType = "openparrot-delegated+jwt";
    public const string UserTokenUse = "user";
    public const string ServiceTokenUse = "service";
    public const string DelegatedTokenUse = "delegated";

    public const string ClaimUserId = JwtRegisteredClaimNames.Sub;
    public const string ClaimEmail = JwtRegisteredClaimNames.Email;
    public const string ClaimDisplayName = "name";
    public const string ClaimRole = "role";
    public const string ClaimPrincipal = "principal";
    public const string ClaimScopes = "scopes";
    public const string ClaimPrincipalKind = "openparrot:principalKind";
    public const string ClaimAuthorizedParty = "azp";
    public const string ClaimTargetAudience = "openparrot:audience";
    public const string ClaimResource = "resource";
    public const string ClaimCertificateBinding = "cnf";
    public const string ClaimTokenUse = "token_use";
    public const string ClaimSecurityVersion = "security_version";

    public static string Issuer(IConfiguration config) =>
        config["OpenParrot:Identity:Jwt:Issuer"] ?? DefaultIssuer;

    public static string VerificationKeySetPath(IConfiguration config) =>
        config["OpenParrot:Identity:Jwt:VerificationKeySetPath"]
        ?? throw new InvalidOperationException("OpenParrot:Identity:Jwt:VerificationKeySetPath must be configured.");

    public static string UserAudience => DelegatedAudience(OpenParrotServicePrincipals.Connect);

    public static string DelegatedAudience(string serviceName)
    {
        var normalized = NormalizeServiceName(serviceName);
        return $"openparrot.{normalized}";
    }

    public static int AccessTokenLifetimeSeconds(IConfiguration config)
    {
        var raw = config["OpenParrot:Identity:Jwt:AccessTokenLifetimeSeconds"];
        return int.TryParse(raw, out var value) && value > 0 ? value : DefaultAccessTokenLifetimeSeconds;
    }

    public static int RefreshTokenLifetimeSeconds(IConfiguration config)
    {
        var raw = config["OpenParrot:Identity:Jwt:RefreshTokenLifetimeSeconds"];
        return int.TryParse(raw, out var value) && value > 0 ? value : DefaultRefreshTokenLifetimeSeconds;
    }

    public static int InternalServiceTokenLifetimeSeconds(IConfiguration config)
    {
        var raw = config["OpenParrot:Security:InternalServiceTokenLifetimeSeconds"];
        return int.TryParse(raw, out var value) && value > 0 ? value : DefaultInternalServiceTokenLifetimeSeconds;
    }

    public static void ValidateVerificationConfiguration(IConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config["OpenParrot:Identity:Jwt:SigningKey"]))
        {
            throw new InvalidOperationException("OpenParrot:Identity:Jwt:SigningKey is no longer supported; configure the public JWKS bundle.");
        }

        _ = LoadVerificationKeys(config);
    }

    public static bool TryValidateUser(string token, IConfiguration config, out ClaimsPrincipal? principal) =>
        TryValidate(token, config, UserAudience, UserTokenType, UserTokenUse, out principal);

    public static bool TryValidateService(
        string token,
        IConfiguration config,
        string targetService,
        out ClaimsPrincipal? principal) =>
        TryValidate(token, config, DelegatedAudience(targetService), ServiceTokenType, ServiceTokenUse, out principal);

    public static bool TryValidateDelegated(
        string token,
        IConfiguration config,
        string targetService,
        out ClaimsPrincipal? principal) =>
        TryValidate(token, config, DelegatedAudience(targetService), DelegatedTokenType, DelegatedTokenUse, out principal);

    private static bool TryValidate(
        string token,
        IConfiguration config,
        string validAudience,
        string expectedType,
        string expectedUse,
        out ClaimsPrincipal? principal)
    {
        principal = null;
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var unvalidated = handler.ReadJwtToken(token);
            if (!string.Equals(unvalidated.Header.Alg, SecurityAlgorithms.RsaSha256, StringComparison.Ordinal)
                || !string.Equals(unvalidated.Header.Typ, expectedType, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(unvalidated.Header.Kid))
            {
                return false;
            }

            var keys = LoadVerificationKeys(config);
            if (!keys.TryGetValue(unvalidated.Header.Kid, out var key))
            {
                return false;
            }

            var parameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer(config),
                ValidateAudience = true,
                ValidAudience = validAudience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                NameClaimType = ClaimDisplayName,
                RoleClaimType = ClaimRole
            };

            var validated = handler.ValidateToken(token, parameters, out var validatedToken);
            if (validatedToken is not JwtSecurityToken jwt
                || !string.Equals(jwt.Header.Kid, unvalidated.Header.Kid, StringComparison.Ordinal)
                || !string.Equals(validated.FindFirst(ClaimTokenUse)?.Value, expectedUse, StringComparison.Ordinal))
            {
                return false;
            }

            principal = validated;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyDictionary<string, SecurityKey> LoadVerificationKeys(IConfiguration config)
    {
        var path = Path.GetFullPath(VerificationKeySetPath(config));
        var json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("keys", out var keysElement)
            || keysElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("The JWT verification JWKS must contain a keys array.");
        }

        var result = new Dictionary<string, SecurityKey>(StringComparer.Ordinal);
        foreach (var element in keysElement.EnumerateArray())
        {
            if (new[] { "d", "p", "q", "dp", "dq", "qi", "oth" }
                .Any(name => element.TryGetProperty(name, out _)))
            {
                throw new InvalidOperationException("The JWT verification JWKS must not contain private key material.");
            }

            var jwk = new JsonWebKey(element.GetRawText());
            if (!string.Equals(jwk.Kty, "RSA", StringComparison.Ordinal)
                || !string.Equals(jwk.Alg, SecurityAlgorithms.RsaSha256, StringComparison.Ordinal)
                || !string.Equals(jwk.Use, "sig", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(jwk.Kid)
                || string.IsNullOrWhiteSpace(jwk.N)
                || string.IsNullOrWhiteSpace(jwk.E))
            {
                throw new InvalidOperationException("Each JWT verification key must be a kid-tagged RS256 signing key.");
            }

            if (jwk.KeySize < 3072)
            {
                throw new InvalidOperationException("JWT RSA verification keys must be at least 3072 bits.");
            }

            if (!result.TryAdd(jwk.Kid, jwk))
            {
                throw new InvalidOperationException($"Duplicate JWT verification key id '{jwk.Kid}'.");
            }
        }

        if (result.Count == 0)
        {
            throw new InvalidOperationException("The JWT verification JWKS must contain at least one key.");
        }

        return result;
    }

    private static string NormalizeServiceName(string serviceName)
    {
        var normalized = serviceName.Trim().ToLowerInvariant();
        if (!OpenParrotServicePrincipals.All.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentOutOfRangeException(nameof(serviceName), $"Unknown OpenParrot service '{serviceName}'.");
        }
        return normalized;
    }
}
