using System.IdentityModel.Tokens.Jwt;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Identity.Services;

public interface IAccessTokenStateService
{
    Task<AccessTokenIntrospectionResponse> IntrospectAsync(
        AccessTokenIntrospectionRequest request,
        CancellationToken cancellationToken);
    Task<bool> RevokeAsync(string expectedUserId, string accessToken, CancellationToken cancellationToken);
}

public sealed class AccessTokenStateService(
    IdentityDbContext db,
    IConfiguration configuration,
    TimeProvider timeProvider) : IAccessTokenStateService
{
    public async Task<AccessTokenIntrospectionResponse> IntrospectAsync(
        AccessTokenIntrospectionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.UserId)
            || string.IsNullOrWhiteSpace(request.Jti)
            || request.Jti.Length > 64
            || request.SecurityVersion < 1)
        {
            return new AccessTokenIntrospectionResponse(false, "invalid_claims");
        }

        var user = await db.Users
            .AsNoTracking()
            .Where(candidate => candidate.UserId == request.UserId)
            .Select(candidate => new { candidate.Disabled, candidate.SecurityVersion })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return new AccessTokenIntrospectionResponse(false, "account_missing");
        }
        if (user.Disabled)
        {
            return new AccessTokenIntrospectionResponse(false, "account_disabled");
        }
        if (user.SecurityVersion != request.SecurityVersion)
        {
            return new AccessTokenIntrospectionResponse(false, "security_version_changed");
        }
        if (await db.AccessTokenRevocations.AsNoTracking().AnyAsync(item => item.Jti == request.Jti, cancellationToken))
        {
            return new AccessTokenIntrospectionResponse(false, "token_revoked");
        }

        return new AccessTokenIntrospectionResponse(true);
    }

    public async Task<bool> RevokeAsync(string expectedUserId, string accessToken, CancellationToken cancellationToken)
    {
        if (!OpenParrotJwt.TryValidateUser(accessToken, configuration, out var principal) || principal is null)
        {
            return false;
        }
        var userId = principal.FindFirst(OpenParrotJwt.ClaimUserId)?.Value;
        var jti = principal.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;
        var expiration = principal.FindFirst(JwtRegisteredClaimNames.Exp)?.Value;
        if (!string.Equals(userId, expectedUserId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(jti)
            || jti.Length > 64
            || !long.TryParse(expiration, out var expiresUnix))
        {
            return false;
        }

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
        if (expiresAt <= timeProvider.GetUtcNow())
        {
            return true;
        }
        if (!await db.AccessTokenRevocations.AnyAsync(item => item.Jti == jti, cancellationToken))
        {
            db.AccessTokenRevocations.Add(new AccessTokenRevocationEntity
            {
                Jti = jti!,
                UserId = userId!,
                CreatedAt = timeProvider.GetUtcNow(),
                ExpiresAt = expiresAt
            });
            SecurityAuditOutbox.Add(db, "identity", "RevokeAccessToken", userId,
                "individual access-token identifier revoked until expiry", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
        }
        return true;
    }
}
