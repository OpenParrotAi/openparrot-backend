using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;

namespace OpenParrot.Identity.Services;

public sealed class IdentitySecurityCleanupService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    IdentitySecurityPolicyOptions policy,
    ILogger<IdentitySecurityCleanupService> logger) : BackgroundService
{
    private static readonly Meter Meter = new("OpenParrot.Identity.SecurityCleanup", "1.0.0");
    private static readonly Counter<long> DeletedCounter = Meter.CreateCounter<long>("openparrot.identity.security_cleanup.deleted");
    private readonly TimeSpan interval = TimeSpan.FromMinutes(policy.SecurityCleanupIntervalMinutes);
    private readonly TimeSpan passwordResetRetention = TimeSpan.FromHours(policy.PasswordResetRetentionHours);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await CleanupAsync(stoppingToken);
        using var timer = new PeriodicTimer(interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CleanupAsync(stoppingToken);
        }
    }

    public async Task CleanupAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var now = timeProvider.GetUtcNow();
            var resetCutoff = now - passwordResetRetention;
            var resetRows = await db.PasswordResetTokens
                .Where(token => token.ExpiresAt < resetCutoff || (token.RedeemedAt != null && token.RedeemedAt < resetCutoff))
                .ExecuteDeleteAsync(ct);
            var bucketRows = await db.AuthRateLimitBuckets
                .Where(bucket => bucket.WindowEndsAt < now)
                .ExecuteDeleteAsync(ct);
            var revokedJtis = await db.AccessTokenRevocations
                .Where(revocation => revocation.ExpiresAt < now)
                .OrderBy(revocation => revocation.ExpiresAt)
                .Take(policy.AccessTokens.RevocationCleanupBatchSize)
                .Select(revocation => revocation.Jti)
                .ToArrayAsync(ct);
            var revocationRows = revokedJtis.Length == 0
                ? 0
                : await db.AccessTokenRevocations
                    .Where(revocation => revokedJtis.Contains(revocation.Jti))
                    .ExecuteDeleteAsync(ct);

            DeletedCounter.Add(resetRows, new KeyValuePair<string, object?>("kind", "password_reset"));
            DeletedCounter.Add(bucketRows, new KeyValuePair<string, object?>("kind", "auth_rate_limit"));
            DeletedCounter.Add(revocationRows, new KeyValuePair<string, object?>("kind", "access_token_revocation"));
            if (resetRows > 0 || bucketRows > 0)
            {
                logger.LogInformation(
                    "Identity security cleanup deleted {PasswordResetRows} password-reset rows and {RateLimitRows} auth rate-limit rows.",
                    resetRows,
                    bucketRows);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Identity security cleanup failed.");
        }
    }
}
