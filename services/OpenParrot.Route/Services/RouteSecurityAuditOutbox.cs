using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public static class RouteSecurityAuditOutbox
{
    public static async Task AddErasureIfMissingAsync(
        RouteDbContext db, UserErasureDispatchRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var eventId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{request.JobId}:route:erasure"))).ToLowerInvariant();
        if (await db.SecurityAuditOutbox.AnyAsync(row => row.EventId == eventId, ct)) return;
        db.SecurityAuditOutbox.Add(new RouteSecurityAuditOutboxEntity
        {
            EventId = eventId,
            Scope = "erasure",
            Action = "EraseUserData",
            UserId = null,
            Status = "success",
            Details = "Route-owned user data erasure dispatched.",
            CreatedAt = now,
            NextAttemptAt = now
        });
    }
}

public sealed class RouteSecurityAuditOutboxRelay(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    OpenParrotAuditOutboxPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<RouteSecurityAuditOutboxRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RelayOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Route security audit outbox relay iteration failed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(policy.RelayIntervalSeconds), stoppingToken);
        }
    }

    internal async Task RelayOnceAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var now = timeProvider.GetUtcNow();
        var rows = await db.SecurityAuditOutbox
            .Where(row => row.DeliveredAt == null && row.DeadLetteredAt == null && (row.NextAttemptAt == null || row.NextAttemptAt <= now))
            .OrderBy(row => row.CreatedAt).Take(policy.BatchSize).ToListAsync(ct);
        var sessionBaseUrl = configuration["OpenParrot:SessionBaseUrl"]
            ?? throw new InvalidOperationException("OpenParrot:SessionBaseUrl must be configured.");
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        foreach (var row in rows)
        {
            try
            {
                using var response = await client.PostAsJsonAsync($"{sessionBaseUrl.TrimEnd('/')}/api/audit/events",
                    new AuditEvent(row.EventId, "route", row.Scope, row.Action, null, row.UserId, row.Status, row.Details, row.CreatedAt), ct);
                response.EnsureSuccessStatusCode();
                row.DeliveredAt = now;
                row.LastErrorCode = null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                RecordFailure(row, now, policy);
                logger.LogWarning("Route security audit event {EventId} delivery attempt {AttemptCount} failed.", row.EventId, row.AttemptCount);
            }
        }
        await db.SaveChangesAsync(ct);
        var cutoff = now.AddDays(-policy.DeadLetterRetentionDays);
        await db.SecurityAuditOutbox.Where(row => row.DeadLetteredAt != null && row.DeadLetteredAt < cutoff).ExecuteDeleteAsync(ct);
    }

    private static void RecordFailure(RouteSecurityAuditOutboxEntity row, DateTimeOffset now, OpenParrotAuditOutboxPolicyOptions policy)
    {
        row.AttemptCount++;
        row.LastErrorCode = "audit_delivery_failed";
        if (row.AttemptCount >= policy.MaximumAttempts) row.DeadLetteredAt = now;
        else
        {
            var exponent = Math.Min(row.AttemptCount - 1, 30);
            var delay = Math.Min(policy.RetryMaximumSeconds, checked((long)policy.RetryBaseSeconds * (1L << exponent)));
            row.NextAttemptAt = now.AddSeconds(delay);
        }
    }
}
