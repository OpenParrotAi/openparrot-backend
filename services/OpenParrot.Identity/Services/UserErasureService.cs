using System.Text.Json;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenParrot.Shared.Data;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Identity.Services;

public sealed class UserErasureService(
    IdentityDbContext db,
    TokenService tokens,
    IdentitySecurityPolicyOptions policy,
    TimeProvider timeProvider)
{
    public async Task<UserErasureJobResponse?> RequestAsync(string userId, CancellationToken ct, bool selfService = false)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // All account transitions use this lock before locking individual users.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(184735091);", ct);
        var user = await db.Users
            .FromSqlInterpolated($@"SELECT * FROM ""Users"" WHERE ""UserId"" = {userId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (user is null)
        {
            await transaction.CommitAsync(ct);
            return null;
        }

        // The user-row lock serializes erasure requests for this user. Rechecking the
        // unique job inside the same transaction closes the check/create race without
        // relying on a uniqueness violation as normal control flow.
        var existing = await db.UserErasureJobs
            .SingleOrDefaultAsync(x => x.UserId == userId, ct);
        if (existing is not null)
        {
            var requestedAt = timeProvider.GetUtcNow();
            if (!selfService && existing.Status != "completed"
                && (existing.LeaseExpiresAt is null || existing.LeaseExpiresAt <= requestedAt))
            {
                existing.Status = "pending";
                existing.NextAttemptAt = requestedAt;
                existing.LeaseId = null;
                existing.LeaseExpiresAt = null;
                if (existing.AttemptCount >= policy.Erasure.MaximumAttempts) existing.AttemptCount = 0;
                await db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);
            return Map(existing, timeProvider.GetUtcNow());
        }

        if (string.Equals(user.Role, UserRole.Admin.ToString(), StringComparison.OrdinalIgnoreCase) && !user.Disabled)
        {
            var enabledAdmins = await db.Users.CountAsync(x => x.Role == UserRole.Admin.ToString() && !x.Disabled, ct);
            if (enabledAdmins <= 1) throw new InvalidOperationException("The last enabled administrator cannot be erased.");
        }

        user.Disabled = true;
        var now = timeProvider.GetUtcNow();
        user.UpdatedAt = now;

        // Lock the provisioning row as the per-user lifecycle lease. An unclaimed (or
        // expired) job is cancelled in this transaction; an active attempt is left for
        // the erasure worker to wait out before it dispatches downstream cleanup.
        var provisioning = await db.PersonalVaultProvisioningJobs
            .FromSqlInterpolated($@"SELECT * FROM ""PersonalVaultProvisioningJobs"" WHERE ""UserId"" = {userId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (provisioning is not null
            && (provisioning.LeaseId is null || provisioning.LeaseExpiresAt is null || provisioning.LeaseExpiresAt <= now))
        {
            db.PersonalVaultProvisioningJobs.Remove(provisioning);
        }
        await db.SaveChangesAsync(ct);
        await tokens.RevokeAllSessionsAsync(userId, initiatedByAdmin: !selfService, ct);
        var startAt = selfService ? now.AddDays(14) : now;
        var job = new UserErasureJobEntity
        {
            JobId = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Pseudonym = $"erased-{Guid.NewGuid():N}",
            Status = "pending",
            RequestedAt = now,
            AutomaticStartAt = selfService ? startAt : null,
            DeadlineAt = startAt.AddHours(policy.Erasure.CompletionSlaHours),
            NextAttemptAt = startAt
        };
        db.UserErasureJobs.Add(job);
        SecurityAuditOutbox.Add(db, "identity", "RequestUserErasure", userId,
            "account disabled and durable erasure requested", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Map(job, now);
    }

    public async Task<UserErasureJobResponse?> GetAsync(string jobId, CancellationToken ct)
    {
        var job = await db.UserErasureJobs.AsNoTracking().SingleOrDefaultAsync(x => x.JobId == jobId, ct);
        return job is null ? null : Map(job, timeProvider.GetUtcNow());
    }

    public static UserErasureJobResponse Map(UserErasureJobEntity job, DateTimeOffset now) => new(
        job.JobId, job.Status, job.RequestedAt, job.DeadlineAt, job.CompletedAt,
        job.AttemptCount, job.NextAttemptAt, job.StartedAt is not null && job.CompletedAt is null && now > job.DeadlineAt)
    { AutomaticStartAt = job.AutomaticStartAt, StartedAt = job.StartedAt, LastErrorCode = job.LastErrorCode };
}

public sealed class UserErasureWorker(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    JwtTokenIssuer jwtTokenIssuer,
    IConfiguration configuration,
    IdentitySecurityPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<UserErasureWorker> logger) : BackgroundService
{
    private sealed class CleanupPendingException : Exception;

    private sealed record ClaimedJob(
        string JobId,
        string UserId,
        string Pseudonym,
        string LeaseId,
        DateTimeOffset LeaseExpiresAt,
        int AttemptCount);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Drain ready work; a retry scheduled in the future cannot starve new requests.
                for (var count = 0; count < policy.Erasure.BatchSize; count++)
                    if (!await ProcessReadyAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogError(ex, "User erasure worker iteration failed."); }
            if (stoppingToken.IsCancellationRequested) break;
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, policy.Erasure.RetryIntervalSeconds)), stoppingToken);
        }
    }

    public async Task ProcessOneAsync(CancellationToken ct)
        => await ProcessReadyAsync(ct);

    private async Task<bool> ProcessReadyAsync(CancellationToken ct)
    {
        var job = await TryClaimAsync(ct);
        if (job is null) return false;

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attemptCts.CancelAfter(TimeSpan.FromSeconds(policy.PersonalVaultProvisioning.RequestTimeoutSeconds));
        try
        {
            var request = new UserErasureDispatchRequest(job.JobId, job.UserId, job.Pseudonym, policy.Erasure.BatchSize);
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            if (!await CaptureAttachmentsAsync(job, request, client, attemptCts.Token)) return true;
            using (var scope = scopeFactory.CreateScope())
            {
                var manifest = await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().UserErasureJobs
                    .AsNoTracking().SingleAsync(x => x.JobId == job.JobId, attemptCts.Token);
                request = request with { OwnedAgentIds = manifest.OwnedAgentIds, OwnedJobs = ReadOwnedJobs(manifest.OwnedJobIds) };
            }
            var allCompleted = true;
            foreach (var target in new[]
                     {
                         (Key: "SessionBaseUrl", Audience: OpenParrotServicePrincipals.Session, Scope: OpenParrotSecurity.ScopeSessionsWrite),
                         (Key: "SettingsBaseUrl", Audience: OpenParrotServicePrincipals.Settings, Scope: OpenParrotSecurity.ScopeSettingsWrite),
                         (Key: "RouteBaseUrl", Audience: OpenParrotServicePrincipals.Route, Scope: OpenParrotSecurity.ScopeRouteWrite),
                         (Key: "WorkspaceBaseUrl", Audience: OpenParrotServicePrincipals.Workspace, Scope: OpenParrotCapabilities.WorkspaceStorageWrite)
                     })
            {
                if (!await StillOwnLeaseAsync(job, attemptCts.Token)) return true;

                var baseUrl = configuration[$"OpenParrot:{target.Key}"]
                    ?? throw new InvalidOperationException($"OpenParrot:{target.Key} must be configured.");
                var accessToken = jwtTokenIssuer.IssueInternalServiceToken(
                    OpenParrotServicePrincipals.Identity,
                    target.Audience,
                    target.Scope);
                using var httpRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl.TrimEnd('/')}/api/internal/user-erasure")
                {
                    Content = JsonContent.Create(request)
                };
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var response = await client.SendAsync(httpRequest, attemptCts.Token);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<UserErasureDispatchResponse>(
                                 cancellationToken: attemptCts.Token)
                    ?? throw new HttpRequestException("Erasure response was empty.");
                allCompleted &= result.Completed;
            }
            if (!allCompleted)
            {
                await ContinueCleanupAsync(job, waitForWriters: false, ct);
                return true;
            }

            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                var keys = await db.UserErasureJobs.AsNoTracking().Where(x => x.JobId == job.JobId)
                    .Select(x => x.AttachmentStorageKeys).SingleAsync(attemptCts.Token);
                var connect = configuration["OpenParrot:ConnectBaseUrl"]
                    ?? throw new InvalidOperationException("OpenParrot:ConnectBaseUrl must be configured.");
                if (!await StillOwnLeaseAsync(job, attemptCts.Token)) return true;
                using var cleanup = new HttpRequestMessage(HttpMethod.Post, $"{connect.TrimEnd('/')}/api/internal/user-attachment-erasure")
                { Content = JsonContent.Create(new UserAttachmentErasureRequest(job.UserId, keys) { OwnedAgentIds = request.OwnedAgentIds }) };
                cleanup.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtTokenIssuer.IssueInternalServiceToken(
                    OpenParrotServicePrincipals.Identity, OpenParrotServicePrincipals.Connect, OpenParrotCapabilities.UserAttachmentsErase));
                using var result = await client.SendAsync(cleanup, attemptCts.Token);
                result.EnsureSuccessStatusCode();
                var completed = await result.Content.ReadFromJsonAsync<UserErasureDispatchResponse>(cancellationToken: attemptCts.Token);
                if (completed?.Completed != true) throw new HttpRequestException("Attachment erasure is incomplete.");
            }

            await CompleteAsync(job, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown abandons the ownership token. Another worker may reclaim it
            // after the finite lease expires; it must not overlap this cancellation.
            throw;
        }
        catch (CleanupPendingException)
        {
            await ContinueCleanupAsync(job, waitForWriters: true, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            await MarkFailedAsync(job, ct);
        }
        return true;
    }

    private static UserErasureOwnedJob[] ReadOwnedJobs(IEnumerable<string> stored)
        => stored.Select(raw => JsonSerializer.Deserialize<UserErasureOwnedJob>(raw)
            ?? throw new InvalidOperationException("Invalid erasure resource manifest.")).ToArray();

    private async Task<bool> CaptureAttachmentsAsync(ClaimedJob job, UserErasureDispatchRequest request, HttpClient client, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        if (await db.UserErasureJobs.AnyAsync(x => x.JobId == job.JobId && x.AttachmentsCollected, ct)) return true;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var agents = new HashSet<string>(StringComparer.Ordinal);
        var jobs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, audience, capability) in new[]
                 { ("SettingsBaseUrl", OpenParrotServicePrincipals.Settings, OpenParrotSecurity.ScopeSettingsWrite),
                   ("RouteBaseUrl", OpenParrotServicePrincipals.Route, OpenParrotSecurity.ScopeRouteWrite),
                   ("SessionBaseUrl", OpenParrotServicePrincipals.Session, OpenParrotSecurity.ScopeSessionsWrite) })
        {
            if (!await StillOwnLeaseAsync(job, ct)) return false;
            var url = configuration[$"OpenParrot:{name}"] ?? throw new InvalidOperationException("Erasure target is missing.");
            using var message = new HttpRequestMessage(HttpMethod.Post, $"{url.TrimEnd('/')}/api/internal/user-erasure")
            { Content = JsonContent.Create(request with { CollectAttachmentsOnly = true, OwnedAgentIds = agents.ToArray(), OwnedJobs = ReadOwnedJobs(jobs) }) };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtTokenIssuer.IssueInternalServiceToken(
                OpenParrotServicePrincipals.Identity, audience, capability));
            using var response = await client.SendAsync(message, ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<UserErasureDispatchResponse>(cancellationToken: ct)
                ?? throw new HttpRequestException("Attachment capture response is empty.");
            if (!result.Completed) throw new CleanupPendingException();
            keys.UnionWith(result.StorageKeys);
            agents.UnionWith(result.OwnedAgentIds);
            jobs.UnionWith(result.OwnedJobs.Select(x => JsonSerializer.Serialize(x)));
        }
        // No source rows are deleted until this durable manifest is committed.
        var now = timeProvider.GetUtcNow();
        return await db.UserErasureJobs.Where(x => x.JobId == job.JobId && x.LeaseId == job.LeaseId && x.LeaseExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AttachmentStorageKeys, keys.ToArray())
                .SetProperty(x => x.OwnedAgentIds, agents.ToArray()).SetProperty(x => x.OwnedJobIds, jobs.ToArray())
                .SetProperty(x => x.AttachmentsCollected, true), ct) == 1;
    }

    private async Task<ClaimedJob?> TryClaimAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var jobs = await db.UserErasureJobs
            .FromSqlInterpolated($@"
                SELECT * FROM ""UserErasureJobs""
                WHERE ""Status"" <> 'completed'
                  AND ""AttemptCount"" < {policy.Erasure.MaximumAttempts}
                  AND (""NextAttemptAt"" IS NULL OR ""NextAttemptAt"" <= {now})
                  AND (""LeaseExpiresAt"" IS NULL OR ""LeaseExpiresAt"" <= {now})
                ORDER BY CASE WHEN ""StartedAt"" IS NULL THEN 0 ELSE 1 END, ""NextAttemptAt"", ""RequestedAt""
                LIMIT 1
                FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct);
        var job = jobs.FirstOrDefault();
        if (job?.UserId is null || job.Pseudonym is null)
        {
            await transaction.CommitAsync(ct);
            return null;
        }

        var provisioning = await db.PersonalVaultProvisioningJobs
            .FromSqlInterpolated($@"SELECT * FROM ""PersonalVaultProvisioningJobs"" WHERE ""UserId"" = {job.UserId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (provisioning is not null
            && provisioning.LeaseId is not null
            && provisioning.LeaseExpiresAt is not null
            && provisioning.LeaseExpiresAt > now)
        {
            job.NextAttemptAt = provisioning.LeaseExpiresAt;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return null;
        }
        if (provisioning is not null)
        {
            db.PersonalVaultProvisioningJobs.Remove(provisioning);
        }

        var leaseId = Guid.NewGuid().ToString("N");
        var leaseExpiresAt = now.AddSeconds(policy.PersonalVaultProvisioning.LeaseSeconds);
        job.Status = "running";
        if (job.StartedAt is null)
        {
            job.StartedAt = now;
            job.DeadlineAt = now.AddHours(policy.Erasure.CompletionSlaHours);
        }
        job.AttemptCount++;
        job.NextAttemptAt = now.AddSeconds(policy.Erasure.RetryIntervalSeconds);
        job.LeaseId = leaseId;
        job.LeaseExpiresAt = leaseExpiresAt;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new ClaimedJob(
            job.JobId,
            job.UserId,
            job.Pseudonym,
            leaseId,
            leaseExpiresAt,
            job.AttemptCount);
    }

    private async Task<bool> StillOwnLeaseAsync(ClaimedJob job, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        return await db.UserErasureJobs.AsNoTracking().AnyAsync(
            candidate => candidate.JobId == job.JobId
                         && candidate.LeaseId == job.LeaseId
                         && candidate.LeaseExpiresAt > now,
            ct);
    }

    private async Task CompleteAsync(ClaimedJob job, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(184735091);", ct);
        var owned = await db.UserErasureJobs
            .FromSqlInterpolated($@"
                SELECT * FROM ""UserErasureJobs""
                WHERE ""JobId"" = {job.JobId}
                  AND ""LeaseId"" = {job.LeaseId}
                FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (owned is null || owned.LeaseExpiresAt is null || owned.LeaseExpiresAt <= now)
        {
            await transaction.CommitAsync(ct);
            return;
        }

        var user = await db.Users.SingleOrDefaultAsync(candidate => candidate.UserId == job.UserId, ct);
        await UserErasureFence.MarkAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(), job.UserId, ct);
        await db.RefreshTokens.Where(x => x.UserId == job.UserId).ExecuteDeleteAsync(ct);
        await db.PasswordResetTokens.Where(x => x.UserId == job.UserId).ExecuteDeleteAsync(ct);
        await db.AccessTokenRevocations.Where(x => x.UserId == job.UserId).ExecuteDeleteAsync(ct);
        await db.SecurityAuditOutbox.Where(x => x.UserId == job.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserId, (string?)null)
                .SetProperty(x => x.Details, "Personal account data erased."), ct);
        if (user is not null) db.Users.Remove(user);
        owned.Status = "completed";
        owned.CompletedAt = now;
        owned.NextAttemptAt = null;
        owned.LastErrorCode = null;
        owned.LeaseId = null;
        owned.LeaseExpiresAt = null;
        owned.UserId = null;
        owned.Pseudonym = null;
        owned.AttachmentStorageKeys = [];
        owned.OwnedAgentIds = [];
        owned.OwnedJobIds = [];
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task MarkFailedAsync(ClaimedJob job, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        var deadLettered = job.AttemptCount >= policy.Erasure.MaximumAttempts;
        var retryAt = now.AddSeconds(policy.Erasure.RetryIntervalSeconds);
        if (retryAt < job.LeaseExpiresAt) retryAt = job.LeaseExpiresAt;

        var affected = await db.UserErasureJobs
            .Where(candidate => candidate.JobId == job.JobId && candidate.LeaseId == job.LeaseId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.Status, deadLettered ? "dead-letter" : "retrying")
                .SetProperty(candidate => candidate.NextAttemptAt, deadLettered ? null : retryAt)
                .SetProperty(candidate => candidate.LastErrorCode, "downstream_erasure_failed")
                .SetProperty(candidate => candidate.LeaseId, deadLettered ? null : job.LeaseId)
                .SetProperty(candidate => candidate.LeaseExpiresAt, deadLettered ? null : job.LeaseExpiresAt),
                ct);
        if (affected == 0) return;

        logger.LogWarning(
            "User erasure job {JobId} attempt {AttemptCount} did not complete.",
            job.JobId,
            job.AttemptCount);
    }

    private async Task ContinueCleanupAsync(ClaimedJob job, bool waitForWriters, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        var next = waitForWriters ? now.AddSeconds(Math.Min(60, policy.Erasure.RetryIntervalSeconds)) : now;
        await db.UserErasureJobs.Where(x => x.JobId == job.JobId && x.LeaseId == job.LeaseId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "retrying")
                .SetProperty(x => x.AttemptCount, x => Math.Max(0, x.AttemptCount - 1))
                .SetProperty(x => x.NextAttemptAt, next).SetProperty(x => x.LastErrorCode, (string?)null)
                .SetProperty(x => x.LeaseId, (string?)null).SetProperty(x => x.LeaseExpiresAt, (DateTimeOffset?)null), ct);
    }
}
