using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Identity.Services;

public sealed class TokenService
{
    private const string RevocationReasonRotated = "Rotated";
    private const string RevocationReasonReplayDetected = "ReplayDetected";
    private const string RevocationReasonExpired = "Expired";
    private const string RevocationReasonUserLogout = "UserLogout";
    private const string RevocationReasonUserLogoutAll = "UserLogoutAll";
    private const string RevocationReasonAdminRevoked = "AdminRevoked";
    private const string RevocationReasonAdminRevokedAll = "AdminRevokedAll";

    private readonly IdentityDbContext _db;
    private readonly IConfiguration _config;
    private readonly JwtTokenIssuer _jwtIssuer;
    private readonly SessionPolicyOptions _sessionPolicies;
    private readonly IdentitySecurityPolicyOptions _securityPolicy;
    private readonly TimeProvider _timeProvider;

    public TokenService(
        IdentityDbContext db,
        IConfiguration config,
        JwtTokenIssuer jwtIssuer,
        SessionPolicyOptions sessionPolicies,
        IdentitySecurityPolicyOptions securityPolicy,
        TimeProvider timeProvider)
    {
        _db = db;
        _config = config;
        _jwtIssuer = jwtIssuer;
        _sessionPolicies = sessionPolicies;
        _securityPolicy = securityPolicy;
        _timeProvider = timeProvider;
    }

    public async Task<AuthTokenResponse> IssueAsync(UserEntity user, string? deviceName, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        now = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
        var role = Enum.TryParse<UserRole>(user.Role, true, out var parsed) ? parsed : UserRole.User;
        var sessionPolicy = role == UserRole.Admin ? SessionPolicyKind.Admin : SessionPolicyKind.EndUserApp;
        var lifetimePolicy = _sessionPolicies.Resolve(sessionPolicy);
        var access = _jwtIssuer.IssueAccessToken(
            user.UserId,
            user.Email,
            user.DisplayName,
            role,
            user.SecurityVersion,
            now,
            lifetimePolicy.AccessTokenLifetimeSeconds);
        var accessExpires = now.AddSeconds(lifetimePolicy.AccessTokenLifetimeSeconds);

        var refresh = SecretGenerator.NewOpaqueToken();
        var sessionId = Guid.NewGuid().ToString("N");
        var absoluteExpires = now.AddSeconds(lifetimePolicy.AbsoluteLifetimeSeconds);
        var refreshExpires = Min(now.AddSeconds(lifetimePolicy.IdleTimeoutSeconds), absoluteExpires);
        _db.RefreshTokens.Add(new RefreshTokenEntity
        {
            TokenHash = TokenHasher.Hash(refresh),
            UserId = user.UserId,
            SessionId = sessionId,
            DeviceName = NormalizeDeviceName(deviceName),
            SessionPolicy = sessionPolicy.ToString(),
            SessionStartedAt = now,
            AbsoluteExpiresAt = absoluteExpires,
            IssuedAt = now,
            LastUsedAt = now,
            ExpiresAt = refreshExpires
        });
        await _db.SaveChangesAsync(ct);

        return new AuthTokenResponse(
            access,
            refresh,
            accessExpires,
            refreshExpires,
            await MapUserToDtoAsync(user, ct),
            sessionId,
            sessionPolicy,
            absoluteExpires);
    }

    public async Task<RefreshResult> RefreshAsync(string refreshToken, string? requestedDeviceName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)
            || refreshToken.Trim().Length > _securityPolicy.RefreshTokens.MaximumTokenLength)
        {
            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        var now = _timeProvider.GetUtcNow();
        var hash = TokenHasher.Hash(refreshToken);
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var entity = await _db.RefreshTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(token => token.TokenHash == hash, ct);
        if (entity is null)
        {
            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        var user = await _db.Users.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.UserId == entity.UserId, ct);
        if (user is null || user.Disabled)
        {
            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        var sessionPolicy = ParsePolicy(entity.SessionPolicy);
        if (sessionPolicy == SessionPolicyKind.Legacy || entity.AbsoluteExpiresAt is null)
        {
            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        if (entity.ExpiresAt <= now || entity.AbsoluteExpiresAt <= now)
        {
            if (entity.RevokedAt is null)
            {
                await _db.RefreshTokens
                    .Where(token => token.TokenHash == hash && token.RevokedAt == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(token => token.RevokedAt, now)
                        .SetProperty(token => token.RevocationReason, RevocationReasonExpired), ct);
                await transaction.CommitAsync(ct);
            }
            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        if (entity.RevokedAt is not null)
        {
            if (string.Equals(entity.RevocationReason, RevocationReasonRotated, StringComparison.OrdinalIgnoreCase))
            {
                await RevokeSessionInternalAsync(entity.UserId, entity.SessionId, RevocationReasonReplayDetected, now, replayDetectedAt: now, ct);
                await transaction.CommitAsync(ct);
                return new RefreshResult(RefreshStatus.ReplayDetected, null);
            }

            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        var consumed = await _db.RefreshTokens
            .Where(token => token.TokenHash == hash
                && token.RevokedAt == null
                && token.ExpiresAt > now
                && token.AbsoluteExpiresAt != null
                && token.AbsoluteExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(token => token.LastUsedAt, now)
                .SetProperty(token => token.RevokedAt, now)
                .SetProperty(token => token.RevocationReason, RevocationReasonRotated), ct);
        if (consumed != 1)
        {
            await transaction.RollbackAsync(ct);
            return await HandleFailedConsumeAsync(hash, now, ct);
        }

        var role = Enum.TryParse<UserRole>(user.Role, true, out var parsedRole) ? parsedRole : UserRole.User;
        var expectedPolicy = role == UserRole.Admin ? SessionPolicyKind.Admin : SessionPolicyKind.EndUserApp;
        if (sessionPolicy != expectedPolicy)
        {
            await transaction.RollbackAsync(ct);
            await RevokeSessionInternalAsync(entity.UserId, entity.SessionId, "PolicyChanged", now, replayDetectedAt: null, ct);
            return new RefreshResult(RefreshStatus.Invalid, null);
        }

        var lifetimePolicy = _sessionPolicies.Resolve(sessionPolicy);
        var access = _jwtIssuer.IssueAccessToken(
            user.UserId,
            user.Email,
            user.DisplayName,
            role,
            user.SecurityVersion,
            now,
            lifetimePolicy.AccessTokenLifetimeSeconds);
        var accessExpires = now.AddSeconds(lifetimePolicy.AccessTokenLifetimeSeconds);

        var newRefresh = SecretGenerator.NewOpaqueToken();
        var newRefreshHash = TokenHasher.Hash(newRefresh);
        var absoluteExpires = entity.AbsoluteExpiresAt.Value;
        var refreshExpires = Min(now.AddSeconds(lifetimePolicy.IdleTimeoutSeconds), absoluteExpires);
        var deviceName = NormalizeDeviceName(requestedDeviceName) ?? entity.DeviceName;

        await _db.RefreshTokens
            .Where(token => token.TokenHash == hash)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(token => token.ReplacedByTokenHash, newRefreshHash), ct);
        _db.RefreshTokens.Add(new RefreshTokenEntity
        {
            TokenHash = newRefreshHash,
            UserId = user.UserId,
            SessionId = entity.SessionId,
            ParentTokenHash = entity.TokenHash,
            DeviceName = deviceName,
            SessionPolicy = sessionPolicy.ToString(),
            SessionStartedAt = entity.SessionStartedAt ?? entity.IssuedAt,
            AbsoluteExpiresAt = absoluteExpires,
            IssuedAt = now,
            LastUsedAt = now,
            ExpiresAt = refreshExpires
        });

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new RefreshResult(
            RefreshStatus.Success,
            new AuthTokenResponse(
                access,
                newRefresh,
                accessExpires,
                refreshExpires,
                await MapUserToDtoAsync(user, ct),
                entity.SessionId,
                sessionPolicy,
                absoluteExpires));
    }

    private async Task<UserDto> MapUserToDtoAsync(UserEntity user, CancellationToken ct)
    {
        var avatar = await _db.UserAvatars.FindAsync([user.UserId], ct);
        return UserStore.MapToDto(user) with { AvatarUpdatedAt = avatar?.UpdatedAt };
    }

    public async Task<IReadOnlyList<RefreshTokenSessionRecord>> ListSessionsAsync(string userId, bool includeRevoked, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var rows = await _db.RefreshTokens
            .Where(token => token.UserId == userId)
            .ToListAsync(ct);

        var sessions = rows
            .OrderBy(token => token.SessionId, StringComparer.Ordinal)
            .ThenByDescending(token => token.IssuedAt)
            .GroupBy(token => token.SessionId, StringComparer.Ordinal)
            .Select(group =>
            {
                var latest = group.OrderByDescending(token => token.IssuedAt).First();
                var active = latest.RevokedAt is null && latest.ExpiresAt > now;
                return new RefreshTokenSessionRecord(
                    SessionId: group.Key,
                    UserId: userId,
                    DeviceName: group.Select(token => token.DeviceName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)),
                    CreatedAt: group.Min(token => token.IssuedAt),
                    LastIssuedAt: latest.IssuedAt,
                    LastUsedAt: group.Max(token => token.LastUsedAt),
                    ExpiresAt: latest.ExpiresAt,
                    Active: active,
                    RevokedAt: latest.RevokedAt,
                    RevocationReason: latest.RevocationReason,
                    ReplayDetectedAt: group.Max(token => token.ReplayDetectedAt),
                    SessionPolicy: ParsePolicy(latest.SessionPolicy),
                    AbsoluteExpiresAt: latest.AbsoluteExpiresAt);
            })
            .OrderByDescending(session => session.LastIssuedAt)
            .ToArray();

        return includeRevoked ? sessions : sessions.Where(session => session.Active).ToArray();
    }

    public async Task<bool> RevokeSessionAsync(string userId, string sessionId, bool initiatedByAdmin, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var affected = await RevokeSessionInternalAsync(
            userId,
            sessionId,
            initiatedByAdmin ? RevocationReasonAdminRevoked : RevocationReasonUserLogout,
            now,
            replayDetectedAt: null,
            ct);

        return affected > 0;
    }

    public async Task<int> RevokeAllSessionsAsync(string userId, bool initiatedByAdmin, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        await _db.Users
            .Where(user => user.UserId == userId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.SecurityVersion, user => user.SecurityVersion + 1)
                .SetProperty(user => user.UpdatedAt, now), ct);
        var activeRows = (await _db.RefreshTokens
            .Where(token => token.UserId == userId)
            .ToListAsync(ct))
            .Where(token => token.RevokedAt is null && token.ExpiresAt >= now)
            .ToArray();

        foreach (var token in activeRows)
        {
            token.RevokedAt = now;
            token.RevocationReason = initiatedByAdmin ? RevocationReasonAdminRevokedAll : RevocationReasonUserLogoutAll;
        }

        SecurityAuditOutbox.Add(_db, "identity", "RevokeAllSessions", userId,
            initiatedByAdmin ? "account-wide revocation initiated by administrator" : "account-wide revocation initiated by user", now);

        await _db.SaveChangesAsync(ct);
        return activeRows.Length;
    }

    public async Task<bool> RevokeByRefreshTokenAsync(string refreshToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(refreshToken) || refreshToken.Length > _securityPolicy.RefreshTokens.MaximumTokenLength)
        {
            return false;
        }

        var hash = TokenHasher.Hash(refreshToken);
        var token = await _db.RefreshTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.TokenHash == hash, ct);
        if (token is null)
        {
            return false;
        }

        var affected = await RevokeSessionInternalAsync(
            token.UserId,
            token.SessionId,
            RevocationReasonUserLogout,
            _timeProvider.GetUtcNow(),
            replayDetectedAt: null,
            ct);
        return affected > 0;
    }

    private async Task<int> RevokeSessionInternalAsync(
        string userId,
        string sessionId,
        string revocationReason,
        DateTimeOffset revokedAt,
        DateTimeOffset? replayDetectedAt,
        CancellationToken ct)
    {
        var activeRows = await _db.RefreshTokens
            .Where(token => token.UserId == userId && token.SessionId == sessionId && token.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var token in activeRows)
        {
            token.RevokedAt = revokedAt;
            token.RevocationReason = revocationReason;
            token.ReplayDetectedAt = replayDetectedAt;
        }

        await _db.SaveChangesAsync(ct);
        return activeRows.Count;
    }

    private static string? NormalizeDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return null;
        }

        var trimmed = deviceName.Trim();
        return trimmed.Length <= 256 ? trimmed : trimmed[..256];
    }

    private async Task<RefreshResult> HandleFailedConsumeAsync(string hash, DateTimeOffset now, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var current = await _db.RefreshTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(token => token.TokenHash == hash, ct);
        if (current is not null
            && string.Equals(current.RevocationReason, RevocationReasonRotated, StringComparison.OrdinalIgnoreCase))
        {
            await RevokeSessionInternalAsync(
                current.UserId,
                current.SessionId,
                RevocationReasonReplayDetected,
                now,
                replayDetectedAt: now,
                ct);
            return new RefreshResult(RefreshStatus.ReplayDetected, null);
        }

        return new RefreshResult(RefreshStatus.Invalid, null);
    }

    private static SessionPolicyKind ParsePolicy(string? value) =>
        Enum.TryParse<SessionPolicyKind>(value, true, out var parsed)
            ? parsed
            : SessionPolicyKind.Legacy;

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) =>
        left <= right ? left : right;
}

public enum RefreshStatus
{
    Invalid,
    Success,
    ReplayDetected
}

public sealed record RefreshResult(RefreshStatus Status, AuthTokenResponse? Response);
