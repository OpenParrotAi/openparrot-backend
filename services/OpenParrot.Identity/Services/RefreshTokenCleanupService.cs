using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;

namespace OpenParrot.Identity.Services;

public sealed class RefreshTokenCleanupService(
    IServiceScopeFactory scopeFactory,
    IdentitySecurityPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<RefreshTokenCleanupService> logger) : BackgroundService
{
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var cutoff = timeProvider.GetUtcNow().AddDays(-policy.RefreshTokens.RetentionDays);
        var hashes = await db.RefreshTokens
            .AsNoTracking()
            .Where(token => token.ExpiresAt < cutoff || (token.RevokedAt != null && token.RevokedAt < cutoff))
            .OrderBy(token => token.ExpiresAt)
            .Select(token => token.TokenHash)
            .Take(policy.RefreshTokens.CleanupBatchSize)
            .ToArrayAsync(cancellationToken);
        if (hashes.Length == 0)
        {
            return 0;
        }

        var deleted = await db.RefreshTokens
            .Where(token => hashes.Contains(token.TokenHash))
            .ExecuteDeleteAsync(cancellationToken);
        logger.LogInformation("Identity refresh cleanup deleted {DeletedCount} retained token rows.", deleted);
        return deleted;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(policy.RefreshTokens.CleanupIntervalMinutes);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Identity refresh-token cleanup failed.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
