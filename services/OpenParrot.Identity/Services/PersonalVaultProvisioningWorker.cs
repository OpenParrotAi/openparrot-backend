using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Identity.Services;

/// <summary>
/// Durably provisions the filesystem root before publishing personal-vault metadata.
/// Job claims are leased so multiple Identity replicas can process the queue safely.
/// </summary>
public sealed class PersonalVaultProvisioningWorker(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    JwtTokenIssuer jwtTokenIssuer,
    IConfiguration configuration,
    IdentitySecurityPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<PersonalVaultProvisioningWorker> logger) : BackgroundService
{
    private sealed record ClaimedJob(string UserId, string WorkspaceId, string LeaseId, int AttemptCount);
    private sealed record PersonalVaultEnsureRequest(string WorkspaceId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var claimed = await ProcessBatchAsync(stoppingToken);
                if (claimed >= policy.PersonalVaultProvisioning.BatchSize) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Personal-vault provisioning worker iteration failed.");
            }

            await Task.Delay(
                TimeSpan.FromSeconds(policy.PersonalVaultProvisioning.PollIntervalSeconds),
                timeProvider,
                stoppingToken);
        }
    }

    /// <summary>Claims and processes one configured batch. Exposed for focused integration tests.</summary>
    public async Task<int> ProcessBatchAsync(CancellationToken cancellationToken)
    {
        var jobs = await ClaimBatchAsync(cancellationToken);
        await Task.WhenAll(jobs.Select(job => ProcessClaimedJobAsync(job, cancellationToken)));
        return jobs.Count;
    }

    private async Task<IReadOnlyList<ClaimedJob>> ClaimBatchAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        var leaseId = Guid.NewGuid().ToString("N");
        var leaseExpiresAt = now.AddSeconds(policy.PersonalVaultProvisioning.LeaseSeconds);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await db.PersonalVaultProvisioningJobs
            .FromSqlInterpolated($@"
                SELECT job.*
                FROM ""PersonalVaultProvisioningJobs"" AS job
                WHERE job.""NextAttemptAt"" <= {now}
                  AND (job.""LeaseExpiresAt"" IS NULL OR job.""LeaseExpiresAt"" <= {now})
                  AND EXISTS (
                      SELECT 1 FROM ""Users"" AS users
                      WHERE users.""UserId"" = job.""UserId"" AND NOT users.""Disabled"")
                  AND NOT EXISTS (
                      SELECT 1 FROM ""UserErasureJobs"" AS erasure
                      WHERE erasure.""UserId"" = job.""UserId"" AND erasure.""Status"" <> 'completed')
                ORDER BY job.""CreatedAt""
                FOR UPDATE SKIP LOCKED
                LIMIT {policy.PersonalVaultProvisioning.BatchSize}")
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            row.LeaseId = leaseId;
            row.LeaseExpiresAt = leaseExpiresAt;
            row.AttemptCount++;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return rows
            .Select(row => new ClaimedJob(row.UserId, row.WorkspaceId, leaseId, row.AttemptCount))
            .ToArray();
    }

    private async Task ProcessClaimedJobAsync(ClaimedJob job, CancellationToken stoppingToken)
    {
        try
        {
            if (await ErasureWasRequestedAsync(job, stoppingToken))
            {
                await DeleteClaimedJobAsync(job, stoppingToken);
                return;
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(policy.PersonalVaultProvisioning.RequestTimeoutSeconds));
            await ProvisionAsync(job, attempt.Token);
            await DeleteClaimedJobAsync(job, stoppingToken);
            logger.LogInformation(
                "Provisioned personal vault {WorkspaceId} for user {UserId} on attempt {AttemptCount}.",
                job.WorkspaceId,
                job.UserId,
                job.AttemptCount);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errorCode = ex is ProvisioningStepException step
                ? step.ErrorCode
                : ex is OperationCanceledException
                    ? "request_timeout"
                    : "unexpected_failure";
            await RescheduleClaimedJobAsync(job, errorCode, stoppingToken);
            logger.LogWarning(
                ex,
                "Personal-vault provisioning for user {UserId} attempt {AttemptCount} failed with {ErrorCode}.",
                job.UserId,
                job.AttemptCount,
                errorCode);
        }
    }

    private async Task ProvisionAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(job.WorkspaceId, "D", out var reservedWorkspaceId))
        {
            throw new ProvisioningStepException("invalid_reserved_workspace_id");
        }

        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        var workspaceBaseUrl = RequiredBaseUrl("WorkspaceBaseUrl");
        var settingsBaseUrl = RequiredBaseUrl("SettingsBaseUrl");
        var workspaceToken = jwtTokenIssuer.IssueInternalServiceToken(
            OpenParrotServicePrincipals.Identity,
            OpenParrotServicePrincipals.Workspace,
            OpenParrotCapabilities.WorkspaceStorageWrite);
        var settingsToken = jwtTokenIssuer.IssueInternalServiceToken(
            OpenParrotServicePrincipals.Identity,
            OpenParrotServicePrincipals.Settings,
            OpenParrotSecurity.ScopeSettingsWrite);

        await SendWorkspaceRequestAsync(
            client,
            HttpMethod.Put,
            workspaceBaseUrl,
            job.UserId,
            reservedWorkspaceId,
            workspaceToken,
            "workspace_stage_failed",
            cancellationToken);

        UserWorkspaceProfile effective;
        try
        {
            var userId = Uri.EscapeDataString(job.UserId);
            using var request = new HttpRequestMessage(
                HttpMethod.Put,
                $"{settingsBaseUrl}/api/internal/users/{userId}/personal-vault")
            {
                Content = JsonContent.Create(new PersonalVaultEnsureRequest(job.WorkspaceId))
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settingsToken);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();
            effective = await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(cancellationToken)
                ?? throw new ProvisioningStepException("settings_response_invalid");
        }
        catch (ProvisioningStepException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or NotSupportedException)
        {
            throw new ProvisioningStepException("settings_publish_failed", ex);
        }

        if (!string.Equals(effective.UserId, job.UserId, StringComparison.Ordinal)
            || !effective.Enabled
            || !effective.IsRuntimePersonalVault
            || !Guid.TryParseExact(effective.WorkspaceId, "D", out var effectiveWorkspaceId))
        {
            throw new ProvisioningStepException("settings_response_invalid");
        }

        if (effectiveWorkspaceId == reservedWorkspaceId) return;

        await SendWorkspaceRequestAsync(
            client,
            HttpMethod.Delete,
            workspaceBaseUrl,
            job.UserId,
            reservedWorkspaceId,
            workspaceToken,
            "unused_workspace_cleanup_failed",
            cancellationToken);
    }

    private static async Task SendWorkspaceRequestAsync(
        HttpClient client,
        HttpMethod method,
        string baseUrl,
        string userId,
        Guid workspaceId,
        string accessToken,
        string errorCode,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(
                method,
                $"{baseUrl}/api/internal/users/{Uri.EscapeDataString(userId)}/workspaces/{workspaceId:D}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new ProvisioningStepException(errorCode, ex);
        }
    }

    private async Task<bool> ErasureWasRequestedAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        return await db.UserErasureJobs.AsNoTracking().AnyAsync(
            erasure => erasure.UserId == job.UserId && erasure.Status != "completed",
            cancellationToken);
    }

    private async Task DeleteClaimedJobAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await db.PersonalVaultProvisioningJobs
            .Where(candidate => candidate.UserId == job.UserId && candidate.LeaseId == job.LeaseId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private async Task RescheduleClaimedJobAsync(
        ClaimedJob job,
        string errorCode,
        CancellationToken cancellationToken)
    {
        var nextAttemptAt = timeProvider.GetUtcNow().Add(CalculateRetryDelay(job.AttemptCount));
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await db.PersonalVaultProvisioningJobs
            .Where(candidate => candidate.UserId == job.UserId && candidate.LeaseId == job.LeaseId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.NextAttemptAt, nextAttemptAt)
                .SetProperty(candidate => candidate.LastErrorCode, errorCode)
                .SetProperty(candidate => candidate.LeaseId, (string?)null)
                .SetProperty(candidate => candidate.LeaseExpiresAt, (DateTimeOffset?)null),
                cancellationToken);
    }

    private TimeSpan CalculateRetryDelay(int attemptCount)
    {
        var seconds = (long)policy.PersonalVaultProvisioning.RetryBaseSeconds;
        for (var iteration = 1;
             iteration < attemptCount && seconds < policy.PersonalVaultProvisioning.RetryMaximumSeconds;
             iteration++)
        {
            seconds = Math.Min(seconds * 2, policy.PersonalVaultProvisioning.RetryMaximumSeconds);
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private string RequiredBaseUrl(string key)
    {
        var value = configuration[$"OpenParrot:{key}"];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ProvisioningStepException("downstream_url_missing");
        }
        return value.TrimEnd('/');
    }

    private sealed class ProvisioningStepException : Exception
    {
        public ProvisioningStepException(string errorCode, Exception? innerException = null)
            : base(errorCode, innerException)
        {
            ErrorCode = errorCode;
        }

        public string ErrorCode { get; }
    }
}
