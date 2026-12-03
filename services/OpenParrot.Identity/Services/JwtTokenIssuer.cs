using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Identity.Services;

/// <summary>Identity-only JWT signer backed by an RS256 private key.</summary>
public sealed class JwtTokenIssuer : IDisposable
{
    private readonly IConfiguration _config;
    private readonly RSA _rsa;
    private readonly RsaSecurityKey _key;
    private readonly SigningCredentials _credentials;

    public JwtTokenIssuer(IConfiguration config)
    {
        _config = config;
        OpenParrotJwt.ValidateVerificationConfiguration(config);

        var keyId = config["OpenParrot:Identity:Jwt:ActiveKeyId"]?.Trim();
        var keyIdPath = config["OpenParrot:Identity:Jwt:ActiveKeyIdPath"]?.Trim();
        if (string.IsNullOrWhiteSpace(keyId) && !string.IsNullOrWhiteSpace(keyIdPath))
        {
            keyId = File.ReadAllText(Path.GetFullPath(keyIdPath)).Trim();
        }
        var privateKeyPath = config["OpenParrot:Identity:Jwt:PrivateKeyPath"]?.Trim();
        var privateKeyDirectory = config["OpenParrot:Identity:Jwt:PrivateKeyDirectory"]?.Trim();
        if (string.IsNullOrWhiteSpace(privateKeyPath)
            && !string.IsNullOrWhiteSpace(privateKeyDirectory)
            && !string.IsNullOrWhiteSpace(keyId))
        {
            privateKeyPath = Path.Combine(privateKeyDirectory, $"{keyId}.pem");
        }
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(privateKeyPath))
        {
            throw new InvalidOperationException("An active JWT key id and OpenParrot:Identity:Jwt:PrivateKeyPath must be configured.");
        }

        var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(Path.GetFullPath(privateKeyPath)));
        if (rsa.KeySize < 3072)
        {
            rsa.Dispose();
            throw new InvalidOperationException("The active JWT RSA private key must be at least 3072 bits.");
        }

        _key = new RsaSecurityKey(rsa)
        {
            KeyId = keyId,
            CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
        };
        _rsa = rsa;
        _credentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256);

        var probe = Issue(
            OpenParrotJwt.UserTokenType,
            OpenParrotJwt.UserTokenUse,
            OpenParrotJwt.UserAudience,
            [new Claim(OpenParrotJwt.ClaimUserId, "configuration-probe")],
            DateTimeOffset.UtcNow,
            60);
        if (!OpenParrotJwt.TryValidateUser(probe, config, out _))
        {
            rsa.Dispose();
            throw new InvalidOperationException("The active JWT private key does not match its public JWKS entry.");
        }
    }

    public void Dispose() => _rsa.Dispose();

    public string IssueAccessToken(
        string userId,
        string email,
        string displayName,
        UserRole role,
        long securityVersion,
        DateTimeOffset? issuedAt = null,
        int? lifetimeSeconds = null)
    {
        var now = issuedAt ?? DateTimeOffset.UtcNow;
        var lifetime = lifetimeSeconds is > 0
            ? lifetimeSeconds.Value
            : OpenParrotJwt.AccessTokenLifetimeSeconds(_config);
        return Issue(
            OpenParrotJwt.UserTokenType,
            OpenParrotJwt.UserTokenUse,
            OpenParrotJwt.UserAudience,
            [
                new Claim(OpenParrotJwt.ClaimUserId, userId),
                new Claim(OpenParrotJwt.ClaimEmail, email),
                new Claim(OpenParrotJwt.ClaimDisplayName, displayName),
                new Claim(OpenParrotJwt.ClaimRole, role.ToString()),
                new Claim(OpenParrotJwt.ClaimSecurityVersion, securityVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim(OpenParrotJwt.ClaimPrincipalKind, OpenParrotPrincipalKind.User.ToString())
            ],
            now,
            lifetime);
    }

    public string IssueInternalServiceToken(
        string principalName,
        string targetAudience,
        string scopes,
        DateTimeOffset? issuedAt = null)
    {
        var now = issuedAt ?? DateTimeOffset.UtcNow;
        var normalizedAudience = targetAudience.Trim().ToLowerInvariant();
        return Issue(
            OpenParrotJwt.ServiceTokenType,
            OpenParrotJwt.ServiceTokenUse,
            OpenParrotJwt.DelegatedAudience(normalizedAudience),
            [
                new Claim(OpenParrotJwt.ClaimUserId, $"service:{principalName}"),
                new Claim(OpenParrotJwt.ClaimPrincipal, principalName),
                new Claim(OpenParrotJwt.ClaimScopes, scopes),
                new Claim(OpenParrotJwt.ClaimPrincipalKind, OpenParrotPrincipalKind.Internal.ToString()),
                new Claim(OpenParrotJwt.ClaimTargetAudience, normalizedAudience)
            ],
            now,
            OpenParrotJwt.InternalServiceTokenLifetimeSeconds(_config));
    }

    public string IssueDelegatedToken(
        string subjectUserId,
        UserRole role,
        string authorizedParty,
        string targetAudience,
        IReadOnlyList<string> capabilities,
        IReadOnlyList<string>? resources,
        string certificateBinding,
        DateTimeOffset? issuedAt = null,
        int? lifetimeSeconds = null)
    {
        var normalizedTarget = targetAudience.Trim().ToLowerInvariant();
        _ = OpenParrotJwt.DelegatedAudience(normalizedTarget);
        var normalizedCapabilities = capabilities
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().Replace('.', ':'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var normalizedResources = (resources ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        var now = issuedAt ?? DateTimeOffset.UtcNow;
        var lifetime = lifetimeSeconds is > 0
            ? lifetimeSeconds.Value
            : Math.Min(OpenParrotJwt.InternalServiceTokenLifetimeSeconds(_config), 120);
        var claims = new List<Claim>
        {
            new(OpenParrotJwt.ClaimUserId, subjectUserId),
            new(OpenParrotJwt.ClaimRole, role.ToString()),
            new(OpenParrotJwt.ClaimPrincipal, authorizedParty),
            new(OpenParrotJwt.ClaimAuthorizedParty, authorizedParty),
            new(OpenParrotJwt.ClaimTargetAudience, normalizedTarget),
            new(OpenParrotJwt.ClaimScopes, string.Join(',', normalizedCapabilities)),
            new(OpenParrotJwt.ClaimPrincipalKind, OpenParrotPrincipalKind.Delegated.ToString()),
            new(OpenParrotJwt.ClaimCertificateBinding, certificateBinding)
        };
        claims.AddRange(normalizedResources.Select(resource => new Claim(OpenParrotJwt.ClaimResource, resource)));

        return Issue(
            OpenParrotJwt.DelegatedTokenType,
            OpenParrotJwt.DelegatedTokenUse,
            OpenParrotJwt.DelegatedAudience(normalizedTarget),
            claims,
            now,
            lifetime);
    }

    private string Issue(
        string tokenType,
        string tokenUse,
        string audience,
        IReadOnlyCollection<Claim> claims,
        DateTimeOffset issuedAt,
        int lifetimeSeconds)
    {
        var subjectClaims = new List<Claim>(claims)
        {
            new(OpenParrotJwt.ClaimTokenUse, tokenUse),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = OpenParrotJwt.Issuer(_config),
            Audience = audience,
            IssuedAt = issuedAt.UtcDateTime,
            NotBefore = issuedAt.UtcDateTime,
            Expires = issuedAt.AddSeconds(lifetimeSeconds).UtcDateTime,
            SigningCredentials = _credentials,
            TokenType = tokenType,
            Subject = new ClaimsIdentity(subjectClaims)
        };
        return new JwtSecurityTokenHandler { MapInboundClaims = false }.CreateEncodedJwt(descriptor);
    }
}
